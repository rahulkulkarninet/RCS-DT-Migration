using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RcsDtMigration.Data;

namespace RcsDtMigration.Configuration;

/// <summary>Configuration parser for migration variables. Ported from config_parser.py.</summary>
public class ConfigParser : IDisposable
{
    private readonly string _variablesFolder;
    private readonly string _dbEnvironment;
    private readonly ILogger _logger;
    private readonly ILoggerFactory _loggerFactory;

    public Dictionary<string, Dictionary<string, object?>> Variables { get; } = new()
    {
        ["vwHost"] = new(),
        ["lookup_variables"] = new(),
        ["metafield_variables"] = new(),
        ["constant_variables"] = new(),
        ["path"] = new(),
    };

    public JsonObject TableKeywords { get; private set; } = new();
    public JsonObject ProcessingStats { get; private set; } = new();
    public JsonObject StagingMetrics { get; private set; } = new();

    public DatabaseHelper? DbHelper { get; private set; }
    private readonly bool _ownsDbConnection;
    public bool DatabaseVarsResolved { get; private set; }

    public ConfigParser(string dbEnvironment, ILoggerFactory loggerFactory, string? variablesFolder = null, DatabaseHelper? sharedDbHelper = null)
    {
        _variablesFolder = variablesFolder ?? Path.Combine(AppContext.BaseDirectory, "variables");
        _dbEnvironment = dbEnvironment;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ConfigParser>();

        DbHelper = sharedDbHelper;
        _ownsDbConnection = sharedDbHelper is null;
    }

    private JsonObject LoadJson(string filename)
    {
        var path = Path.Combine(_variablesFolder, filename);
        try
        {
            var text = File.ReadAllText(path);
            return JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
        }
        catch (FileNotFoundException)
        {
            _logger.LogWarning("{Filename} not found", filename);
            return new JsonObject();
        }
        catch (Exception e)
        {
            _logger.LogError("Error loading {Filename}: {Error}", filename, e.Message);
            return new JsonObject();
        }
    }

    public void LoadConfigs()
    {
        var pathConfig = LoadJson("path_config.json");
        TableKeywords = LoadJson("table_keywords.json");
        ProcessingStats = LoadJson("processing_stats_metrics.json");
        StagingMetrics = LoadJson("staging_metrics.json");
        var migrationConfig = LoadJson("migration_variables.json");

        foreach (var (key, value) in pathConfig)
        {
            Variables["path"][key.ToUpperInvariant()] = JsonValueToObject(value);
        }

        var constants = migrationConfig["migration_variables"]?["constant_variables"]?["variables"]?.AsObject();
        if (constants != null)
        {
            foreach (var (name, config) in constants)
            {
                Variables["constant_variables"][name.ToUpperInvariant()] = JsonValueToObject(config?["default"]);
            }
        }

        var totalVars = Variables.Values.Sum(category => category.Count);
        _logger.LogInformation("Loaded {Total} variables across {Categories} categories", totalVars, Variables.Count);
    }

    public bool InitDatabase()
    {
        if (DbHelper != null)
        {
            _logger.LogInformation("Using shared database connection");
            return true;
        }

        try
        {
            DbHelper = new DatabaseHelper(_dbEnvironment, _loggerFactory.CreateLogger<DatabaseHelper>());
            if (DbHelper.TestConnection().GetValueOrDefault("sqlclient"))
            {
                _logger.LogInformation("Database connected");
                return true;
            }
        }
        catch (Exception e)
        {
            _logger.LogWarning("Database unavailable: {Error}", e.Message);
        }
        return false;
    }

    public void ResolveDatabaseVars()
    {
        if (DbHelper is null) return;

        var migrationConfig = LoadJson("migration_variables.json");
        var migrationVars = migrationConfig["migration_variables"]?.AsObject();
        if (migrationVars is null) return;

        var vwHost = migrationVars["vwHost"]?.AsObject();
        if (vwHost != null && vwHost.Count > 0) ResolveVwHost(vwHost);

        var lookupVars = migrationVars["lookup_variables"]?.AsObject();
        if (lookupVars != null && lookupVars.Count > 0) ResolveLookups(lookupVars);

        var metafieldVars = migrationVars["metafield_variables"]?.AsObject();
        if (metafieldVars != null && metafieldVars.Count > 0) ResolveMetafields(metafieldVars);

        DatabaseVarsResolved = true;
    }

    private void ResolveVwHost(JsonObject config)
    {
        var variables = config["variables"]?.AsObject();
        var queryDetails = config["query_details"]?.AsObject();
        if (variables is null || variables.Count == 0 || queryDetails is null) return;

        try
        {
            var columns = new List<string>();
            foreach (var (varName, varConfig) in variables)
            {
                var column = (string?)varConfig?["column"] ?? "";
                var defaultNode = varConfig?["default"];
                var defaultSql = "NULL";
                if (defaultNode != null && defaultNode.GetValueKind() != JsonValueKind.Null)
                {
                    var defaultStr = defaultNode.ToString();
                    defaultSql = defaultNode.GetValueKind() == JsonValueKind.String ? $"'{defaultStr}'" : defaultStr;
                }
                columns.Add($"ISNULL([{column}], {defaultSql}) AS [{varName}]");
            }

            var query = $@"
            SELECT {string.Join(", ", columns)}
            FROM [{(string?)queryDetails["main_table"]}]
            LEFT JOIN [{(string?)queryDetails["join_table"]}]
            ON {(string?)queryDetails["join_condition"]}";

            var result = DbHelper!.ExecuteQuery(query);
            if (result.Rows.Count > 0)
            {
                var row = result.Rows[0];
                foreach (var varName in variables.Select(v => v.Key))
                {
                    Variables["vwHost"][varName.ToUpperInvariant()] = row[varName] == DBNull.Value ? null : row[varName];
                }
            }
            else
            {
                foreach (var (varName, varConfig) in variables)
                {
                    Variables["vwHost"][varName.ToUpperInvariant()] = JsonValueToObject(varConfig?["default"]);
                }
            }
        }
        catch (Exception e)
        {
            _logger.LogError("Error resolving vwHost variables: {Error}", e.Message);
            foreach (var (varName, varConfig) in variables)
            {
                Variables["vwHost"][varName.ToUpperInvariant()] = JsonValueToObject(varConfig?["default"]);
            }
        }
    }

    private void ResolveLookups(JsonObject config)
    {
        var variables = config["variables"]?.AsObject();
        if (variables is null) return;

        foreach (var (varName, varConfig) in variables)
        {
            try
            {
                var query = $@"
                SELECT [{(string?)varConfig?["column"]}]
                FROM [{(string?)varConfig?["main_table"]}]
                WHERE [{(string?)varConfig?["filter_col"]}] = '{(string?)varConfig?["filter_value"]}'";

                var result = DbHelper!.ExecuteQuery(query);
                if (result.Rows.Count > 0 && result.Rows[0][0] != DBNull.Value)
                {
                    Variables["lookup_variables"][varName.ToUpperInvariant()] = result.Rows[0][0];
                }
                else
                {
                    Variables["lookup_variables"][varName.ToUpperInvariant()] = JsonValueToObject(varConfig?["default"]);
                }
            }
            catch (Exception e)
            {
                _logger.LogError("Error resolving lookup {VarName}: {Error}", varName, e.Message);
                Variables["lookup_variables"][varName.ToUpperInvariant()] = JsonValueToObject(varConfig?["default"]);
            }
        }
    }

    private void ResolveMetafields(JsonObject config)
    {
        var variables = config["variables"]?.AsObject();
        var queryDetails = config["query_details"]?.AsObject();
        if (variables is null) return;

        foreach (var (varName, varConfig) in variables)
        {
            try
            {
                var query = $@"
                SELECT [{(string?)queryDetails?["column"]}]
                FROM [{(string?)queryDetails?["main_table"]}]
                WHERE [{(string?)queryDetails?["filter_col"]}] = '{(string?)varConfig?["filter_value"]}'
                AND [{(string?)queryDetails?["sec_col"]}] = '{(string?)queryDetails?["sec_value"]}'";

                var result = DbHelper!.ExecuteQuery(query);
                Variables["metafield_variables"][varName.ToUpperInvariant()] =
                    result.Rows.Count > 0 && result.Rows[0][0] != DBNull.Value ? result.Rows[0][0] : null;
            }
            catch (Exception e)
            {
                _logger.LogError("Error resolving metafield {VarName}: {Error}", varName, e.Message);
                Variables["metafield_variables"][varName.ToUpperInvariant()] = null;
            }
        }
    }

    private static object? JsonValueToObject(JsonNode? node)
    {
        if (node is null) return null;
        return node.GetValueKind() switch
        {
            JsonValueKind.String => (string?)node,
            JsonValueKind.Number => node.AsValue().TryGetValue<long>(out var l) ? l : node.AsValue().GetValue<double>(),
            JsonValueKind.True or JsonValueKind.False => (bool?)node,
            JsonValueKind.Null => null,
            _ => node.ToJsonString(),
        };
    }

    public object? GetVariable(string name, string? category = null)
    {
        name = name.ToUpperInvariant();
        if (category != null)
        {
            return Variables.TryGetValue(category, out var vars) && vars.TryGetValue(name, out var value) ? value : null;
        }
        foreach (var categoryVars in Variables.Values)
        {
            if (categoryVars.TryGetValue(name, out var value)) return value;
        }
        return null;
    }

    public Dictionary<string, object?> GetCategoryVariables(string category)
        => Variables.GetValueOrDefault(category, new Dictionary<string, object?>());

    public string? GetTableName(string keyword) => (string?)TableKeywords[keyword.ToUpperInvariant()];

    public JsonObject? GetStagingMetrics(string tableName) => StagingMetrics[tableName]?.AsObject();

    public JsonObject? GetProcessingConfig(string tableName) => ProcessingStats[tableName]?.AsObject();

    public void PrintSummary()
    {
        Console.WriteLine("\n=== Configuration Summary ===");
        foreach (var (category, vars) in Variables)
        {
            if (vars.Count > 0) Console.WriteLine($"{category}: {vars.Count} variables");
        }
        Console.WriteLine($"Table Keywords: {TableKeywords.Count} mappings");
        Console.WriteLine($"Staging Metrics: {StagingMetrics.Count} configurations");
        Console.WriteLine($"Processing Stats: {ProcessingStats.Count} configurations");
        Console.WriteLine("===============================\n");
    }

    public void Run()
    {
        LoadConfigs();
        if (InitDatabase())
        {
            ResolveDatabaseVars();
        }
        PrintSummary();
        DbHelper?.CloseConnections();
    }

    /// <summary>Clean up resources - only close the connection if this instance created it.</summary>
    public void Cleanup()
    {
        if (DbHelper != null && _ownsDbConnection)
        {
            DbHelper.CloseConnections();
            _logger.LogInformation("ConfigParser closed own database connection");
        }
        else if (DbHelper != null)
        {
            _logger.LogDebug("ConfigParser using shared connection - not closing");
        }
    }

    public void Dispose() => Cleanup();
}

using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Staging;

/// <summary>
/// Accumulate calculate_financials-style metrics across streamed chunks (or a single
/// whole-table frame). Chunk-wise aggregation must be exact, not approximate: sum/count/
/// max/min compose directly, but an average of per-chunk averages is wrong when chunks
/// differ in size, so avg tracks running sum and count and divides at the end.
/// </summary>
public class FinancialAccumulator
{
    private class Metric
    {
        public required string Column { get; init; }
        public required string Key { get; init; }
        public string Type { get; init; } = "sum";
    }

    private class MetricState
    {
        public double Sum;
        public int Count;
        public double? Max;
        public double? Min;
        public bool Seen;
    }

    private readonly string _tableName;
    private readonly ILogger _logger;
    private readonly List<Metric> _metrics = new();
    private readonly Dictionary<string, MetricState> _state = new();

    public bool Active => _metrics.Count > 0;

    /// <param name="tableStagingMetrics">The staging_metrics.json entry for this table (null if the table has none configured).</param>
    public FinancialAccumulator(JsonObject? tableStagingMetrics, string tableName, ILogger logger)
    {
        _tableName = tableName;
        _logger = logger;

        var metricsArray = tableStagingMetrics?["metrics"]?.AsArray();
        if (metricsArray != null)
        {
            foreach (var node in metricsArray)
            {
                var metric = node?.AsObject();
                var column = (string?)metric?["column"];
                var key = (string?)metric?["result_column"] ?? column;
                if (!string.IsNullOrEmpty(column) && !string.IsNullOrEmpty(key))
                {
                    _metrics.Add(new Metric { Column = column, Key = key, Type = ((string?)metric?["type"] ?? "sum").ToLowerInvariant() });
                }
            }
        }
        else if (tableStagingMetrics != null)
        {
            // Old flat format fallback: { "metric_name": "column_name", "base_config": {...} }
            foreach (var (name, value) in tableStagingMetrics)
            {
                if (name == "base_config") continue;
                if (value?.GetValueKind() == JsonValueKind.String)
                {
                    _metrics.Add(new Metric { Column = (string)value!, Key = name, Type = "sum" });
                }
            }
        }

        foreach (var metric in _metrics)
        {
            _state[metric.Key] = new MetricState();
        }
    }

    public void Update(DataTable frame)
    {
        if (_metrics.Count == 0 || frame.Rows.Count == 0) return;

        var lowered = frame.Columns.Cast<DataColumn>()
            .ToDictionary(c => c.ColumnName.ToLowerInvariant(), c => c.ColumnName);

        foreach (var metric in _metrics)
        {
            var state = _state[metric.Key];
            if (!lowered.TryGetValue(metric.Column.ToLowerInvariant(), out var actualColumn)) continue;

            state.Seen = true;
            double sum = 0;
            int count = 0;
            double? max = null, min = null;

            foreach (DataRow row in frame.Rows)
            {
                if (!TryToDouble(row[actualColumn], out var value)) continue;
                sum += value;
                count++;
                max = max is null ? value : Math.Max(max.Value, value);
                min = min is null ? value : Math.Min(min.Value, value);
            }
            if (count == 0) continue;

            state.Sum += sum;
            state.Count += count;
            state.Max = state.Max is null ? max : Math.Max(state.Max.Value, max!.Value);
            state.Min = state.Min is null ? min : Math.Min(state.Min.Value, min!.Value);
        }
    }

    private static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case null or DBNull: result = 0; return false;
            case double d: result = d; return true;
            case decimal m: result = (double)m; return true;
            case int i: result = i; return true;
            case long l: result = l; return true;
            case float f: result = f; return true;
            case string s: return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out result);
            default: result = 0; return false;
        }
    }

    public Dictionary<string, double> Result()
    {
        var summary = new Dictionary<string, double>();
        foreach (var metric in _metrics)
        {
            var state = _state[metric.Key];
            if (!state.Seen)
            {
                summary[metric.Key] = 0.00;
                _logger.LogWarning("{Table} - Column \"{Column}\" not found for {Key}", _tableName, metric.Column, metric.Key);
                continue;
            }

            summary[metric.Key] = metric.Type switch
            {
                "count" => state.Count,
                "avg" or "average" => state.Count > 0 ? Math.Round(state.Sum / state.Count, 2) : 0.00,
                "max" => state.Max is not null ? Math.Round(state.Max.Value, 2) : 0.00,
                "min" => state.Min is not null ? Math.Round(state.Min.Value, 2) : 0.00,
                _ => Math.Round(state.Sum, 2),
            };
        }
        return summary;
    }
}

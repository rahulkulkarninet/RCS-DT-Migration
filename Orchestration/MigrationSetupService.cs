using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace RcsDtMigration.Orchestration;

/// <summary>Encapsulates migration setup/session/load lifecycle operations. Ported from services/setup/migration_setup_service.py.</summary>
public class MigrationSetupService
{
    public Dictionary<string, int> LoadEntityMapping(CustomerProcessor processor)
    {
        try
        {
            if (processor.Config.DbHelper is null)
            {
                processor.Logger.LogError("Database connection not available");
                return processor.EntityMapping;
            }

            const string query = @"
                SELECT
                    Entity as Client_Description,
                    EntityCode as Client_Code,
                    EntityID as Entity_ID
                FROM tblentity
                WHERE Parent_EntityID IS NOT NULL
                ORDER BY EntityCode";

            var result = processor.Config.DbHelper.ExecuteQuery(query);

            if (result.Rows.Count > 0)
            {
                foreach (DataRow row in result.Rows)
                {
                    var entityCode = row["Client_Code"]?.ToString();
                    if (entityCode is null) continue;
                    processor.EntityMapping[entityCode] = Convert.ToInt32(row["Entity_ID"]);
                }
                processor.Logger.LogInformation("Loaded {Count} entity mappings", processor.EntityMapping.Count);
            }
            else
            {
                processor.Logger.LogWarning("No entity mappings found in tblEntity");
            }
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error loading entity mapping: {Error}", e.Message);
            processor.EntityMapping.Clear();
        }

        return processor.EntityMapping;
    }

    /// <summary>Adopt an existing tblLoad row for a resumed run.</summary>
    public string? ReuseMigrationLoadRecord(CustomerProcessor processor, int loadId, int entityId)
    {
        try
        {
            var connection = processor.SharedDbHelper!.GetConnection();
            using var cmd = new SqlCommand("SELECT LoadID, EntityID FROM tblLoad WHERE LoadID = @LoadID", connection);
            cmd.Parameters.AddWithValue("@LoadID", loadId);
            using var reader = cmd.ExecuteReader();

            if (!reader.Read())
            {
                processor.Logger.LogError("Cannot resume LoadID {LoadId}: no such row in tblLoad", loadId);
                return null;
            }

            var resolvedLoadId = reader.GetInt32(0);
            int? foundEntity = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            reader.Close();

            if (foundEntity.HasValue && entityId != foundEntity.Value)
            {
                processor.Logger.LogError(
                    "Refusing to resume LoadID {LoadId}: it belongs to EntityID {Found}, but this customer maps to EntityID {Entity}",
                    loadId, foundEntity, entityId);
                return null;
            }

            processor.Logger.LogInformation("Resuming existing LoadID {LoadId} for EntityID {EntityId}", loadId, entityId);
            return resolvedLoadId.ToString();
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error adopting LoadID {LoadId} for resume: {Error}", loadId, e.Message);
            return null;
        }
    }

    public string? CreateMigrationLoadRecord(CustomerProcessor processor, int entityId)
    {
        var connection = processor.SharedDbHelper!.GetConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var insertCmd = new SqlCommand(
                "INSERT INTO tblLoad (LoadDescription, LoadTypeID, CreateID, CreateTS, EntityID) " +
                "VALUES ('Migration Account Load', 0, 1, GETDATE(), @EntityID)", connection, transaction))
            {
                insertCmd.Parameters.AddWithValue("@EntityID", entityId);
                insertCmd.ExecuteNonQuery();
            }

            using var idCmd = new SqlCommand("SELECT SCOPE_IDENTITY()", connection, transaction);
            var result = idCmd.ExecuteScalar();

            if (result != null && result != DBNull.Value)
            {
                var loadId = Convert.ToInt64(Convert.ToDecimal(result)).ToString();
                transaction.Commit();
                processor.Logger.LogInformation("SUCCESS: Created new load record with LoadID: {LoadId} for EntityID: {EntityId}", loadId, entityId);
                return loadId;
            }

            processor.Logger.LogError("Failed to get LoadID after insert");
            transaction.Rollback();
            return null;
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error creating migration load record for EntityID {EntityId}: {Error}", entityId, e.Message);
            try { transaction.Rollback(); } catch { /* connection may already be broken */ }
            return null;
        }
    }

    /// <summary>Delete the tblLoad row, but only if it has no migrated rows behind it.</summary>
    public bool RollbackLoadRecord(CustomerProcessor processor, string? loadId)
    {
        if (string.IsNullOrEmpty(loadId)) return true;

        try
        {
            var connection = processor.SharedDbHelper!.GetConnection();

            long migratedAccounts;
            using (var countCmd = new SqlCommand("SELECT COUNT_BIG(*) FROM dbo.tblAccount WHERE LoadID = @LoadID", connection))
            {
                countCmd.Parameters.AddWithValue("@LoadID", loadId);
                migratedAccounts = Convert.ToInt64(countCmd.ExecuteScalar());
            }

            if (migratedAccounts > 0)
            {
                processor.Logger.LogError(
                    "NOT deleting LoadID {LoadId}: {Count} migrated account(s) already committed under it. " +
                    "Deleting the load row would leave them orphaned.", loadId, migratedAccounts);
                processor.Logger.LogError("  Resume it:   rerun with --resume-load-id {LoadId}", loadId);
                return false;
            }

            using var deleteCmd = new SqlCommand("DELETE FROM tblLoad WHERE LoadID = @LoadID", connection);
            deleteCmd.Parameters.AddWithValue("@LoadID", loadId);
            var rowsAffected = deleteCmd.ExecuteNonQuery();

            if (rowsAffected > 0)
            {
                processor.Logger.LogInformation("Successfully deleted LoadID {LoadId} from tblLoad", loadId);
                return true;
            }

            processor.Logger.LogWarning("No rows affected when trying to delete LoadID {LoadId}", loadId);
            return false;
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error deleting LoadID {LoadId}: {Error}", loadId, e.Message);
            return false;
        }
    }

    public int? CreateMigrationSession(CustomerProcessor processor)
    {
        var connection = processor.SharedDbHelper!.GetConnection();
        using var transaction = connection.BeginTransaction();
        try
        {
            using (var insertCmd = new SqlCommand(
                @"INSERT INTO tblSession (ContactID, UserName, LoginTime, StatusID)
                  SELECT 1, 'admin', GETDATE(), 1", connection, transaction))
            {
                insertCmd.ExecuteNonQuery();
            }

            using var idCmd = new SqlCommand("SELECT SCOPE_IDENTITY()", connection, transaction);
            var result = idCmd.ExecuteScalar();

            if (result != null && result != DBNull.Value)
            {
                var sessionId = Convert.ToInt32(Convert.ToDecimal(result));
                transaction.Commit();
                processor.Logger.LogInformation("SUCCESS: Created migration session with SessionID: {SessionId}", sessionId);
                return sessionId;
            }

            processor.Logger.LogError("Failed to get SessionID after insert");
            transaction.Rollback();
            return null;
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error creating migration session: {Error}", e.Message);
            try { transaction.Rollback(); } catch { /* connection may already be broken */ }
            return null;
        }
    }

    public bool CloseMigrationSession(CustomerProcessor processor, int? sessionId)
    {
        if (!sessionId.HasValue) return true;

        try
        {
            var connection = processor.SharedDbHelper!.GetConnection();
            using var cmd = new SqlCommand(
                "UPDATE tblSession SET LogoutTime = GETDATE(), StatusID = 0 WHERE SessionID = @SessionID", connection);
            cmd.Parameters.AddWithValue("@SessionID", sessionId.Value);
            var rowsAffected = cmd.ExecuteNonQuery();

            if (rowsAffected > 0)
            {
                processor.Logger.LogInformation("Successfully closed SessionID {SessionId}", sessionId);
                return true;
            }

            processor.Logger.LogWarning("No rows affected when trying to close SessionID {SessionId}", sessionId);
            return false;
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error closing SessionID {SessionId}: {Error}", sessionId, e.Message);
            return false;
        }
    }

    public CustomerSetupResult SetupCustomerMigration(CustomerProcessor processor, string customerCode, string db)
    {
        var stagingLoadId = processor.GenerateStagingLoadId(customerCode, db);

        var setupResult = new CustomerSetupResult
        {
            CustomerCode = customerCode,
            Db = db,
            StagingLoadId = stagingLoadId,
            User = processor.User,
        };

        processor.ProcessingStats.Clear();
        processor.MigrationProcessingStats.Clear();

        try
        {
            if (!processor.SetEntityIdFromCustomerCode(customerCode))
            {
                setupResult.Error = $"[{db}] Customer {customerCode} not found in entity mapping";
                return setupResult;
            }

            processor.StagingLoadId = stagingLoadId;
            setupResult.EntityId = processor.EntityId;

            var sessionId = CreateMigrationSession(processor);
            if (sessionId is null)
            {
                setupResult.Error = "Failed to create migration session";
                return setupResult;
            }

            setupResult.SessionId = sessionId;
            processor.CurrentSessionId = sessionId;

            string? loadId = processor.ResumeLoadId.HasValue
                ? ReuseMigrationLoadRecord(processor, processor.ResumeLoadId.Value, processor.EntityId!.Value)
                : CreateMigrationLoadRecord(processor, processor.EntityId!.Value);

            if (loadId is null)
            {
                CloseMigrationSession(processor, sessionId);
                setupResult.Error = "Failed to create migration load record";
                return setupResult;
            }

            setupResult.LoadId = loadId;
            processor.CurrentLoadId = loadId;

            processor.Config.Variables["constant_variables"]["LoadID"] = int.Parse(loadId);
            processor.Config.Variables["constant_variables"]["CurrentSessionID"] = sessionId;
            processor.Config.Variables["constant_variables"]["StagingLoadID"] = processor.StagingLoadId;

            setupResult.SetupSuccess = true;
            processor.Logger.LogInformation(
                "Migration setup complete for [{Db}] {CustomerCode}: LoadID={LoadId}, SessionID={SessionId}, EntityID={EntityId}, StagingLoadID={StagingLoadId}, User={User}",
                db, customerCode, loadId, sessionId, processor.EntityId, processor.StagingLoadId, processor.User);
        }
        catch (Exception e)
        {
            setupResult.Error = $"Unexpected error during setup: {e.Message}";
            processor.Logger.LogError("Error setting up migration for {CustomerCode}: {Error}", customerCode, e.Message);
        }

        return setupResult;
    }

    public bool CleanupCustomerMigration(CustomerProcessor processor, string? loadId = null, int? sessionId = null, bool rollback = false)
    {
        var success = true;
        loadId ??= processor.CurrentLoadId;
        sessionId ??= processor.CurrentSessionId;

        try
        {
            if (sessionId.HasValue)
            {
                if (!CloseMigrationSession(processor, sessionId))
                {
                    success = false;
                    processor.Logger.LogWarning("Failed to close SessionID {SessionId}", sessionId);
                }
            }

            if (!string.IsNullOrEmpty(loadId) && rollback)
            {
                if (!RollbackLoadRecord(processor, loadId))
                {
                    success = false;
                    processor.Logger.LogWarning("Failed to rollback LoadID {LoadId}", loadId);
                }
            }
            else if (!string.IsNullOrEmpty(loadId))
            {
                processor.Logger.LogInformation("Keeping LoadID {LoadId} (successful migration)", loadId);
            }

            processor.CurrentLoadId = null;
            processor.CurrentSessionId = null;

            return success;
        }
        catch (Exception e)
        {
            processor.Logger.LogError("Error during migration cleanup: {Error}", e.Message);
            return false;
        }
    }
}

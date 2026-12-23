using System.Data.Common;

namespace Equibles.TestSupport;

// Only for disposable test databases: restore the production guard before any test runs.
public static class ImmutableEvidenceTestReset
{
    public static async Task Run(DbConnection connection, Func<Task> reset)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            ALTER TABLE "EquityDirectorySourceRecord" DISABLE TRIGGER equity_directory_source_evidence_no_truncate;
            DO $reset$ BEGIN
                IF to_regclass('"HoldingsCorrectionEvidence"') IS NOT NULL THEN
                    ALTER TABLE "HoldingsCorrectionEvidence" DISABLE TRIGGER "TR_HoldingsCorrectionEvidence_Immutable";
                END IF;
                IF to_regclass('"IdentityCapture"') IS NOT NULL THEN
                    ALTER TABLE "IdentityObservation" DISABLE TRIGGER "TR_IdentityObservation_AppendOnly";
                    ALTER TABLE "IdentityObservationSet" DISABLE TRIGGER "TR_IdentityObservationSet_AppendOnly";
                    ALTER TABLE "IdentityCapture" DISABLE TRIGGER "TR_IdentityCapture_AppendOnly";
                END IF;
            END $reset$;
            """;
        await command.ExecuteNonQueryAsync();
        try
        {
            await reset();
        }
        finally
        {
            command.CommandText = """
                ALTER TABLE "EquityDirectorySourceRecord" ENABLE TRIGGER equity_directory_source_evidence_no_truncate;
                DO $reset$ BEGIN
                    IF to_regclass('"HoldingsCorrectionEvidence"') IS NOT NULL THEN
                        ALTER TABLE "HoldingsCorrectionEvidence" ENABLE TRIGGER "TR_HoldingsCorrectionEvidence_Immutable";
                    END IF;
                    IF to_regclass('"IdentityCapture"') IS NOT NULL THEN
                        ALTER TABLE "IdentityObservation" ENABLE TRIGGER "TR_IdentityObservation_AppendOnly";
                        ALTER TABLE "IdentityObservationSet" ENABLE TRIGGER "TR_IdentityObservationSet_AppendOnly";
                        ALTER TABLE "IdentityCapture" ENABLE TRIGGER "TR_IdentityCapture_AppendOnly";
                    END IF;
                END $reset$;
                """;
            await command.ExecuteNonQueryAsync();
        }
    }
}

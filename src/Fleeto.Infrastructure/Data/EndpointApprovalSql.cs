namespace Fleeto.Infrastructure.Data;

/// <summary>
/// Rules of the approval of endpoints that live in the database (0.9.0, deployment tokens, migration DeploymentTokens), next to the
/// check constraint that keeps a pending endpoint agent-only:
/// <list type="bullet">
/// <item>only fleeto-signer creates a pending endpoint (enrollment with a deployment token), and nobody makes an approved one pending;</item>
/// <item>only web approves one (a user with "Approve endpoints"), and nobody else changes the approval state;</item>
/// <item>the workers may delete an endpoint only while it is pending: the automatic rejection after 14 days is the one deletion they do.</item>
/// </list>
/// The migrator and other roles (tests) are not limited.
/// </summary>
public static class EndpointApprovalSql
{
    public const string Up = """
        CREATE OR REPLACE FUNCTION fleeto_endpoint_approval() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF TG_OP = 'DELETE' THEN
            IF current_user = 'fleeto_workers' AND OLD."ApprovalState" <> 'Pending' THEN
              RAISE EXCEPTION 'The workers delete only endpoints that wait for approval' USING ERRCODE = 'insufficient_privilege';
            END IF;
            RETURN OLD;
          END IF;

          IF TG_OP = 'INSERT' THEN
            IF NEW."ApprovalState" = 'Pending' AND current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_workers') THEN
              RAISE EXCEPTION 'Only fleeto-signer enrolls an endpoint that waits for approval' USING ERRCODE = 'insufficient_privilege';
            END IF;
            RETURN NEW;
          END IF;

          IF NEW."ApprovalState" IS DISTINCT FROM OLD."ApprovalState" AND current_user IN ('fleeto_web', 'fleeto_gateway', 'fleeto_signer', 'fleeto_workers') THEN
            IF NOT (current_user = 'fleeto_web' AND OLD."ApprovalState" = 'Pending' AND NEW."ApprovalState" = 'Approved') THEN
              RAISE EXCEPTION 'Only web approves an endpoint that waits for approval' USING ERRCODE = 'insufficient_privilege';
            END IF;
          END IF;
          RETURN NEW;
        END $$;

        CREATE TRIGGER "TR_Endpoints_Approval" BEFORE INSERT OR UPDATE OR DELETE ON "Endpoints"
          FOR EACH ROW EXECUTE FUNCTION fleeto_endpoint_approval();
        """;

    public const string Down = """
        DROP TRIGGER IF EXISTS "TR_Endpoints_Approval" ON "Endpoints";
        DROP FUNCTION IF EXISTS fleeto_endpoint_approval();
        """;
}

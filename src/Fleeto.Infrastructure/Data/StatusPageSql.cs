namespace Fleeto.Infrastructure.Data;

/// <summary>
/// Database rules of the status pages (0.9.0). The client of a row may be null (the general page), and a composite foreign key does not check
/// a row with a null column, so triggers keep the client of every row equal to that of its parent.
/// </summary>
public static class StatusPageSql
{
    public const string Up = """
        -- Arguments: the parent table and the column that points at it.
        CREATE OR REPLACE FUNCTION fleeto_status_client() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE parent_client uuid;
        BEGIN
          EXECUTE format('SELECT "ClientId" FROM %I WHERE "Id" = $1', TG_ARGV[0]) INTO parent_client
            USING (to_jsonb(NEW) ->> TG_ARGV[1])::uuid;
          IF NEW."ClientId" IS DISTINCT FROM parent_client THEN
            RAISE EXCEPTION 'ClientId of % must equal the ClientId of its parent', TG_TABLE_NAME USING ERRCODE = 'integrity_constraint_violation';
          END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER "TR_StatusComponents_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusPageId" ON "StatusComponents"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusPages', 'StatusPageId');
        CREATE TRIGGER "TR_StatusTargets_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusComponentId" ON "StatusTargets"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusComponents', 'StatusComponentId');
        CREATE TRIGGER "TR_StatusTargetPeriods_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusTargetId" ON "StatusTargetPeriods"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusTargets', 'StatusTargetId');
        CREATE TRIGGER "TR_StatusPeriods_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusComponentId" ON "StatusPeriods"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusComponents', 'StatusComponentId');
        CREATE TRIGGER "TR_StatusComponentDays_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusComponentId" ON "StatusComponentDays"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusComponents', 'StatusComponentId');
        CREATE TRIGGER "TR_StatusEvents_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusPageId" ON "StatusEvents"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusPages', 'StatusPageId');
        CREATE TRIGGER "TR_StatusEventTexts_Client" BEFORE INSERT OR UPDATE OF "ClientId", "StatusEventId" ON "StatusEventTexts"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_client('StatusEvents', 'StatusEventId');
        CREATE TRIGGER "TR_StatusPages_ClientIdImmutable" BEFORE UPDATE OF "ClientId" ON "StatusPages"
          FOR EACH ROW EXECUTE FUNCTION fleeto_client_id_immutable();

        -- An event is about a component of its own page.
        CREATE OR REPLACE FUNCTION fleeto_status_event_component() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF NEW."StatusComponentId" IS NOT NULL AND NOT EXISTS (
              SELECT 1 FROM "StatusComponents" c WHERE c."Id" = NEW."StatusComponentId" AND c."StatusPageId" = NEW."StatusPageId") THEN
            RAISE EXCEPTION 'An event can only name a component of its own page' USING ERRCODE = 'integrity_constraint_violation';
          END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER "TR_StatusEvents_Component" BEFORE INSERT OR UPDATE OF "StatusComponentId", "StatusPageId" ON "StatusEvents"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_event_component();

        -- The page of a client takes endpoints of that client only; the general page shows shared services, of whichever client they are.
        CREATE OR REPLACE FUNCTION fleeto_status_endpoint_client() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE component_client uuid;
        BEGIN
          SELECT "ClientId" INTO component_client FROM "StatusComponents" WHERE "Id" = NEW."StatusComponentId";
          IF component_client IS NOT NULL AND component_client <> NEW."ClientId" THEN
            RAISE EXCEPTION 'A component cannot use an endpoint of another client' USING ERRCODE = 'integrity_constraint_violation';
          END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER "TR_StatusComponentEndpoints_Client" BEFORE INSERT OR UPDATE ON "StatusComponentEndpoints"
          FOR EACH ROW EXECUTE FUNCTION fleeto_status_endpoint_client();
        """;

    public const string Down = """
        DROP FUNCTION IF EXISTS fleeto_status_client() CASCADE;
        DROP FUNCTION IF EXISTS fleeto_status_event_component() CASCADE;
        DROP FUNCTION IF EXISTS fleeto_status_endpoint_client() CASCADE;
        """;
}

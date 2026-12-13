-- Run in a fresh administrator session, inside the documented transaction.
-- All inputs are independent operator literals; never run ledger code here.
SAVEPOINT beam_archive;
SET LOCAL search_path=pg_catalog,pg_temp;
DO $archive$
DECLARE
    pool text:=current_setting('beam_case.pool'); proof text:=current_setting('beam_case.proof');
    claim text:=current_setting('beam_case.claim'); ticket uuid:=current_setting('beam_case.case_id')::uuid;
    evidence text:=current_setting('beam_case.evidence_sha256'); verdict text:=current_setting('beam_case.decision');
    snapshot jsonb:=current_setting('beam_case.legacy_record')::jsonb;
    target bigint:=current_setting('beam_case.block_id')::bigint;
    marker text:=current_setting('beam_case.previous_marker');
    status text:=current_setting('beam_case.previous_status');
    review jsonb;
BEGIN
    IF current_user<>session_user OR current_database()<>current_setting('beam_case.database')
        OR current_setting('beam_case.ledger_review')<>'all origins, balances and wallet batches reconciled'
        OR proof!~'^[0-9]+:[0-9A-F]{64}$' OR claim!~'^[0-9A-F]{64}$' OR pool=''
        OR evidence!~'^[0-9a-f]{64}$' OR verdict NOT IN ('accepted','rejected') OR target<=0
        OR marker !~ '^beam-(accepted|released|late-credit|ready)-v1:.+$'
        OR status NOT IN ('confirmed','orphaned','pending','quarantined')
        OR jsonb_typeof(snapshot)<>'array' OR jsonb_array_length(snapshot)<>2 OR snapshot='[null,null]'::jsonb THEN
        RAISE EXCEPTION 'Invalid historical Beam decision archive inputs';
    END IF;
    CREATE SCHEMA IF NOT EXISTS miningcore_beam_control;
    IF (SELECT nspowner<>session_user::regrole FROM pg_namespace WHERE nspname='miningcore_beam_control')
        OR EXISTS(SELECT FROM pg_namespace n,LATERAL aclexplode(n.nspacl) a WHERE n.nspname='miningcore_beam_control'
              AND a.grantee<>n.nspowner AND (a.privilege_type<>'USAGE' OR a.is_grantable)) THEN
        RAISE EXCEPTION 'Unsafe historical Beam archive namespace';
    END IF;
    CREATE TABLE IF NOT EXISTS miningcore_beam_control.legacy_archive (
        ledger name NOT NULL,poolid text NOT NULL,proofkey text NOT NULL,claimkey text NOT NULL,
        original jsonb NOT NULL,resolution smallint NOT NULL CHECK(resolution IN (1,2)),resolutionaudit jsonb NOT NULL,
        PRIMARY KEY(ledger,poolid,proofkey,claimkey));
    IF (SELECT relowner<>session_user::regrole FROM pg_class WHERE oid='miningcore_beam_control.legacy_archive'::regclass)
        OR EXISTS(SELECT FROM pg_class c,LATERAL aclexplode(c.relacl) a WHERE c.oid='miningcore_beam_control.legacy_archive'::regclass
            AND a.grantee<>c.relowner AND (a.privilege_type<>'SELECT' OR a.is_grantable))
        OR EXISTS(SELECT FROM pg_attribute WHERE attrelid='miningcore_beam_control.legacy_archive'::regclass AND attacl IS NOT NULL) THEN
        RAISE EXCEPTION 'Unsafe historical Beam archive privileges';
    END IF;
    ALTER TABLE miningcore_beam_control.legacy_archive ADD COLUMN IF NOT EXISTS binding_review jsonb;
    ALTER TABLE miningcore_beam_control.legacy_archive ADD COLUMN IF NOT EXISTS status_review jsonb;
    review:=jsonb_build_object('case',ticket,'evidence_sha256',evidence,'decision',verdict,
        'blockid',target,'previous_marker',marker,'previous_status',status,'actor',session_user,'at',clock_timestamp());
    INSERT INTO miningcore_beam_control.legacy_archive(ledger,poolid,proofkey,claimkey,original,resolution,resolutionaudit)
        VALUES('public',pool,proof,claim,snapshot,CASE verdict WHEN 'accepted' THEN 1 ELSE 2 END,
            review||jsonb_build_object('legacy',snapshot)) ON CONFLICT DO NOTHING;
    IF NOT FOUND THEN
        -- Append exactly one independent binding review alongside an older,
        -- otherwise identical verdict. Never replace or merge into the original.
        UPDATE miningcore_beam_control.legacy_archive a
        SET binding_review=review||jsonb_build_object('prior_audit_sha256',
                encode(sha256(convert_to(a.resolutionaudit::text,'UTF8')),'hex'))
        WHERE (a.ledger,a.poolid,a.proofkey,a.claimkey)=('public',pool,proof,claim)
          AND a.original=snapshot AND a.resolutionaudit->'legacy'=snapshot
          AND a.resolution=CASE verdict WHEN 'accepted' THEN 1 ELSE 2 END
          AND a.resolutionaudit->>'case'<>ticket::text AND a.binding_review IS NULL
          AND NOT (a.resolutionaudit ?| ARRAY['blockid','previous_marker']);
        IF NOT FOUND THEN
            UPDATE miningcore_beam_control.legacy_archive a
            SET status_review=review||jsonb_build_object('prior_audit_sha256',encode(sha256(convert_to(
                jsonb_build_array(a.resolutionaudit,a.binding_review)::text,'UTF8')),'hex'))
            WHERE (a.ledger,a.poolid,a.proofkey,a.claimkey)=('public',pool,proof,claim)
              AND a.original=snapshot AND a.resolutionaudit->'legacy'=snapshot AND a.status_review IS NULL
              AND a.resolution=CASE verdict WHEN 'accepted' THEN 1 ELSE 2 END
              AND a.resolutionaudit->>'case'<>ticket::text AND a.binding_review->>'case' IS DISTINCT FROM ticket::text
              AND coalesce(a.binding_review,a.resolutionaudit)->'blockid'=to_jsonb(target)
              AND coalesce(a.binding_review,a.resolutionaudit)->>'previous_marker'=marker
              AND NOT (coalesce(a.binding_review,'{}')||a.resolutionaudit ? 'previous_status');
            IF NOT FOUND THEN RAISE EXCEPTION 'Archive differs or already has a binding review; original evidence retained'; END IF;
        END IF;
    END IF;
END
$archive$;
RELEASE SAVEPOINT beam_archive;

-- Run once as the database administrator in MailArchiver.
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';
DO $guard$
BEGIN
    IF current_database() <> 'MailArchiver' THEN
        RAISE EXCEPTION 'Expected MailArchiver';
    END IF;
    IF (SELECT count(*) FROM mail_archiver."MailAccounts"
        WHERE "Name"='archive' AND "Username"='archive'
          AND "ImapServer"='192.168.101.161' AND "ImapPort"=19993) <> 1 THEN
        RAISE EXCEPTION 'Expected exactly one matching test account';
    END IF;
END;
$guard$;
CREATE VIEW public.olk15_test_hashes WITH (security_barrier=true) AS
WITH target AS MATERIALIZED (
 SELECT "Id" FROM mail_archiver."MailAccounts"
 WHERE "Name"='archive' AND "Username"='archive'
   AND "ImapServer"='192.168.101.161' AND "ImapPort"=19993
), emails AS MATERIALIZED (
 SELECT e."Id" AS id,
   encode(sha256(convert_to(e."MessageId",'UTF8')),'hex') AS mid,
   encode(sha256(coalesce(e."OriginalBodyText",convert_to(coalesce(e."BodyUntruncatedText",e."Body",''),'UTF8'))),'hex') ||
   encode(sha256(coalesce(e."OriginalBodyHtml",convert_to(coalesce(e."BodyUntruncatedHtml",e."HtmlBody",''),'UTF8'))),'hex') AS body
 FROM mail_archiver."ArchivedEmails" e
 WHERE e."MailAccountId"=(SELECT "Id" FROM target)
), payloads AS MATERIALIZED (
 SELECT e.id, sha256(coalesce(c."Content",a."Content")) AS digest,
   c."Hash" AS recorded, a."Size" IS DISTINCT FROM octet_length(coalesce(c."Content",a."Content")) AS bad_size
 FROM emails e JOIN mail_archiver."EmailAttachments" a ON a."ArchivedEmailId"=e.id
 LEFT JOIN mail_archiver."AttachmentContents" c ON c."Id"=a."AttachmentContentId"
), per_email AS (
 SELECT id, encode(sha256(convert_to(string_agg(coalesce(encode(digest,'hex'),'missing'),'' ORDER BY digest),'UTF8')),'hex') AS parts
 FROM payloads GROUP BY id
), actual AS (
 SELECT e.*,coalesce(p.parts,encode(sha256(''::bytea),'hex')) AS parts
 FROM emails e LEFT JOIN per_email p USING(id)
)
SELECT a.mid, a.body, a.parts,
       (SELECT count(*) FROM payloads p WHERE p.id=a.id) AS part_count,
       (SELECT count(*) FROM payloads p WHERE p.id=a.id AND
           (digest IS NULL OR bad_size OR recorded<>encode(digest,'hex'))) AS invalid_parts
FROM actual a;
REVOKE ALL ON public.olk15_test_hashes FROM PUBLIC;
GRANT SELECT ON public.olk15_test_hashes TO mailreader;
SELECT has_table_privilege('mailreader','public.olk15_test_hashes','SELECT') AS read_access,
       count(*) AS messages, sum(part_count) AS parts, sum(invalid_parts) AS invalid_parts
FROM public.olk15_test_hashes;
COMMIT;

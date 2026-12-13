using Microsoft.Data.Sqlite;

namespace Workmate;

internal sealed partial class MailStore
{
    private static async Task MigratePersonalizationAsync(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = HomeCommand(connection, transaction, """
            CREATE TABLE IF NOT EXISTS mail_home_changes(
                seq INTEGER PRIMARY KEY AUTOINCREMENT,email_id INTEGER NOT NULL,reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_home_change_email ON mail_home_changes(email_id,seq DESC);
            CREATE INDEX IF NOT EXISTS ix_home_attachment_file ON email_attachments(attachment_file_id);
            CREATE TRIGGER IF NOT EXISTS home_email_insert AFTER INSERT ON emails BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(NEW.id,'imported');
            END;
            CREATE TRIGGER IF NOT EXISTS home_email_update AFTER UPDATE ON emails
            WHEN NEW.body_clean IS NOT OLD.body_clean OR NEW.body_text IS NOT OLD.body_text
              OR NEW.body_html_sanitized IS NOT OLD.body_html_sanitized OR NEW.subject IS NOT OLD.subject
              OR NEW.received_at_ms IS NOT OLD.received_at_ms OR NEW.from_address IS NOT OLD.from_address
              OR NEW.to_recipients IS NOT OLD.to_recipients OR NEW.cc_recipients IS NOT OLD.cc_recipients BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(NEW.id,'updated');
            END;
            CREATE TRIGGER IF NOT EXISTS home_email_delete AFTER DELETE ON emails BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(OLD.id,'deleted');
            END;
            CREATE TRIGGER IF NOT EXISTS home_source_insert AFTER INSERT ON email_sources BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(NEW.email_id,'source');
            END;
            CREATE TRIGGER IF NOT EXISTS home_source_update AFTER UPDATE OF folder_name ON email_sources
            WHEN OLD.folder_name IS NOT NEW.folder_name BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(NEW.email_id,'source');
            END;
            CREATE TRIGGER IF NOT EXISTS home_source_delete AFTER DELETE ON email_sources
            WHEN EXISTS(SELECT 1 FROM emails WHERE id=OLD.email_id) BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(OLD.email_id,'source');
            END;
            CREATE TRIGGER IF NOT EXISTS home_attachment_insert AFTER INSERT ON email_attachments BEGIN
                INSERT INTO mail_home_changes(email_id,reason) VALUES(NEW.email_id,'attachment');
            END;
            CREATE TRIGGER IF NOT EXISTS home_conversion_insert AFTER INSERT ON attachment_conversions
            WHEN NEW.markdown_text IS NOT NULL BEGIN
                INSERT INTO mail_home_changes(email_id,reason)
                    SELECT DISTINCT email_id,'attachment' FROM email_attachments WHERE attachment_file_id=NEW.attachment_file_id;
            END;
            CREATE TRIGGER IF NOT EXISTS home_conversion_update AFTER UPDATE OF markdown_text,status ON attachment_conversions
            WHEN NEW.markdown_text IS NOT OLD.markdown_text OR NEW.status IS NOT OLD.status BEGIN
                INSERT INTO mail_home_changes(email_id,reason)
                    SELECT DISTINCT email_id,'attachment' FROM email_attachments WHERE attachment_file_id=NEW.attachment_file_id;
            END;
            CREATE TABLE IF NOT EXISTS mail_home_consumers(
                consumer TEXT PRIMARY KEY,cursor INTEGER NOT NULL,initialized INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS mail_home_batches(
                consumer TEXT NOT NULL REFERENCES mail_home_consumers(consumer),
                batch_id TEXT NOT NULL,digest TEXT NOT NULL,response TEXT NOT NULL,
                policy_version INTEGER NOT NULL REFERENCES mail_agent_policy_versions(policy_version),
                PRIMARY KEY(consumer,batch_id));
            CREATE TABLE IF NOT EXISTS mail_home_email_analysis(
                email_id INTEGER PRIMARY KEY REFERENCES emails(id) ON DELETE CASCADE,
                revision INTEGER NOT NULL,policy_version INTEGER NOT NULL REFERENCES mail_agent_policy_versions(policy_version),
                level TEXT NOT NULL,base_score INTEGER NOT NULL CHECK(base_score BETWEEN 0 AND 4),
                group_title TEXT NOT NULL,reason TEXT NOT NULL,topics TEXT NOT NULL,actions TEXT NOT NULL,issues TEXT NOT NULL,
                updated_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS mail_focus_topics(
                key TEXT PRIMARY KEY,title TEXT NOT NULL,summary TEXT NOT NULL,window_start TEXT NOT NULL,
                window_end TEXT NOT NULL,last_sent INTEGER,updated_at INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS mail_focus_topic_evidence(
                key TEXT REFERENCES mail_focus_topics(key) ON DELETE CASCADE,
                email_id INTEGER REFERENCES emails(id) ON DELETE CASCADE,PRIMARY KEY(key,email_id));
            CREATE TABLE IF NOT EXISTS mail_focus_issues(
                key TEXT PRIMARY KEY,topic_key TEXT REFERENCES mail_focus_topics(key),title TEXT NOT NULL,
                due_date TEXT,status TEXT NOT NULL,scope_known INTEGER NOT NULL,detail TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_home_issue_status ON mail_focus_issues(status,due_date);
            CREATE TABLE IF NOT EXISTS mail_focus_issue_evidence(
                key TEXT REFERENCES mail_focus_issues(key) ON DELETE CASCADE,
                email_id INTEGER REFERENCES emails(id) ON DELETE CASCADE,PRIMARY KEY(key,email_id));
            CREATE INDEX IF NOT EXISTS ix_home_issue_evidence_email ON mail_focus_issue_evidence(email_id);
            CREATE INDEX IF NOT EXISTS ix_home_topic_evidence_email ON mail_focus_topic_evidence(email_id);
            CREATE TABLE IF NOT EXISTS mail_focus_tracking(
                key TEXT PRIMARY KEY,issue_key TEXT NOT NULL REFERENCES mail_focus_issues(key),
                party_key TEXT NOT NULL,party TEXT NOT NULL,requirement_key TEXT NOT NULL,expected TEXT NOT NULL,
                state TEXT NOT NULL,source_email_id INTEGER REFERENCES emails(id) ON DELETE SET NULL,detail TEXT NOT NULL,
                UNIQUE(issue_key,party_key,requirement_key));
            CREATE TABLE IF NOT EXISTS mail_focus_progress(
                tracking_key TEXT REFERENCES mail_focus_tracking(key),key TEXT,occurred_at INTEGER NOT NULL,
                state TEXT NOT NULL,summary TEXT NOT NULL,email_id INTEGER REFERENCES emails(id) ON DELETE SET NULL,
                PRIMARY KEY(tracking_key,key));
            CREATE INDEX IF NOT EXISTS ix_home_progress_date ON mail_focus_progress(tracking_key,occurred_at DESC);
            CREATE TABLE IF NOT EXISTS mail_focus_decisions(
                kind TEXT,key TEXT,value TEXT NOT NULL,updated_at INTEGER NOT NULL,PRIMARY KEY(kind,key));
            CREATE TABLE IF NOT EXISTS mail_home_feedback(
                email_id INTEGER REFERENCES emails(id) ON DELETE CASCADE,day TEXT,opened_at INTEGER NOT NULL,
                PRIMARY KEY(email_id,day));
            CREATE INDEX IF NOT EXISTS ix_home_feedback_opened ON mail_home_feedback(opened_at);
            INSERT OR IGNORE INTO schema_migrations(version,name,applied_at_ms)
                VALUES(22,'mail_home_personalization',unixepoch('subsec')*1000);
            """);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}

import argparse
import datetime
import json
import sqlite3
import shutil
import subprocess
from pathlib import Path

p = argparse.ArgumentParser()
p.add_argument('--db', required=True, type=Path, help='Path to the Workmate SQLite database')
p.add_argument('--apply', action='store_true')
p.add_argument('--backup-only', action='store_true')
p.add_argument('--verified-backup', type=Path)
a = p.parse_args()
db = a.db.resolve(strict=True)
c = sqlite3.connect(str(db), timeout=60)
c.execute('PRAGMA foreign_keys=ON')
schema = c.execute("SELECT name,sql FROM sqlite_master WHERE type IN ('table','trigger') AND name NOT LIKE '%fts_%'").fetchall()
if not a.apply and not a.backup_only:
    print(json.dumps(schema, ensure_ascii=False, indent=2))
    print('EMAILS', c.execute('SELECT count(*),min(coalesce(sent_at_ms,received_at_ms)),max(coalesce(sent_at_ms,received_at_ms)) FROM emails').fetchone())
    raise SystemExit()

# Refuse maintenance while any installed or development instance is running.
processes = subprocess.run(['powershell.exe', '-NoProfile', '-Command',
    "Get-Process | Where-Object {$_.ProcessName -eq 'Workmate' -or $_.ProcessName -like 'Workmate*'} | Select-Object -ExpandProperty Id"],
    capture_output=True, text=True, check=True).stdout.strip()
if processes and not a.backup_only:
    raise RuntimeError('Close Workmate before maintenance: ' + processes)
if shutil.disk_usage(db.parent).free < db.stat().st_size * 3:
    raise RuntimeError('Insufficient free space for backup, transaction and vacuum')
stamp = datetime.datetime.now().strftime('%Y%m%d-%H%M%S')
backup = a.verified_backup or db.parent / 'Backups' / ('mail_knowledge-before-prune-' + stamp + '.db')
backup.parent.mkdir(exist_ok=True)
print('BACKUP', backup, flush=True)
with sqlite3.connect(str(backup)) as b:
    if not a.verified_backup:
        c.backup(b, pages=8192)
    # Use this option only after a separate run has printed BACKUP_VERIFIED.
    if a.verified_backup:
        assert backup.is_file() and backup.stat().st_size > 0
    else:
        assert b.execute('PRAGMA quick_check').fetchall() == [('ok',)], 'Backup check failed'
    before = b.execute('SELECT count(*) FROM emails').fetchone()[0]
print('BACKUP_VERIFIED', before, flush=True)
if a.backup_only:
    print('BACKUP_BYTES', backup.stat().st_size, flush=True)
    raise SystemExit()
c.execute('BEGIN IMMEDIATE')
assert c.execute('SELECT count(*) FROM emails').fetchone()[0] == before
c.execute('CREATE TEMP TABLE removed_emails(id INTEGER PRIMARY KEY)')
c.execute('INSERT INTO removed_emails SELECT id FROM emails ORDER BY coalesce(sent_at_ms,received_at_ms),id LIMIT ?', (before // 2,))
cutoff = c.execute('SELECT max(coalesce(sent_at_ms,received_at_ms)) FROM emails WHERE id IN removed_emails').fetchone()[0]
c.execute('CREATE TEMP TABLE removed_files(id INTEGER PRIMARY KEY)')
c.execute('INSERT INTO removed_files SELECT DISTINCT attachment_file_id FROM email_attachments WHERE email_id IN removed_emails EXCEPT SELECT attachment_file_id FROM email_attachments WHERE email_id NOT IN removed_emails')
counts = {'emails_deleted': before // 2, 'files_deleted': c.execute('SELECT count(*) FROM removed_files').fetchone()[0],
          'conversions_deleted': c.execute('SELECT count(*) FROM attachment_conversions WHERE attachment_file_id IN removed_files').fetchone()[0]}
print('DELETE_PLAN', counts, 'CUTOFF', cutoff, flush=True)
# These indexes also prevent cascade deletion from repeatedly scanning child tables.
c.execute('CREATE INDEX IF NOT EXISTS ix_maintenance_sources_email ON email_sources(email_id)')
c.execute('CREATE INDEX IF NOT EXISTS ix_maintenance_attachments_file ON email_attachments(attachment_file_id)')
c.execute('DELETE FROM emails_fts WHERE rowid IN removed_emails')
c.execute('DELETE FROM attachments_fts WHERE rowid IN removed_files')
c.execute('DELETE FROM legacy_email_text_backup_v15 WHERE email_id IN removed_emails')
c.execute('DELETE FROM company_conversion_jobs WHERE file_id IN removed_files')
c.execute('DELETE FROM company_ocr_pages WHERE file_id IN removed_files')
c.execute("DELETE FROM ai_artifacts WHERE (entity_type='email' AND entity_id IN removed_emails) OR (entity_type IN ('attachment','attachment_file') AND entity_id IN removed_files)")
c.execute('DELETE FROM emails WHERE id IN removed_emails')
c.execute('DELETE FROM attachment_files WHERE id IN removed_files')
assert c.execute('SELECT count(*) FROM emails').fetchone()[0] == before - before // 2
assert not c.execute('PRAGMA foreign_key_check').fetchmany(1)
c.commit()
print('DELETION_COMMITTED; optimizing indexes and compacting', flush=True)
for table in ('emails_fts', 'attachments_fts'):
    c.execute(f"INSERT INTO {table}({table}) VALUES('optimize')")
c.commit()
c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
c.execute('VACUUM')
c.execute('ANALYZE')
c.commit()
assert c.execute('PRAGMA quick_check').fetchall() == [('ok',)]
assert not c.execute('PRAGMA foreign_key_check').fetchmany(1)
c.execute('PRAGMA wal_checkpoint(TRUNCATE)')
counts.update(backup=str(backup), emails_before=before, emails_remaining=before-before//2,
              cutoff_utc=datetime.datetime.fromtimestamp(cutoff/1000, datetime.timezone.utc).isoformat(),
              database_bytes=db.stat().st_size, backup_bytes=backup.stat().st_size)
report = backup.with_suffix('.json')
report.write_text(json.dumps(counts, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps(counts, ensure_ascii=False, indent=2), flush=True)

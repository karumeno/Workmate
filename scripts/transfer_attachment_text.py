"""Transfer successful Workmate attachment text by SHA-256 and byte size."""

import argparse
import collections
import contextlib
import datetime
import re
import sqlite3
import sys
import time
from pathlib import Path


BUNDLE_ID = 0x454B4254
HASH = re.compile(r"[0-9a-fA-F]{64}")
TYPES = ("markitdown", "ocr")


def connection(path, mode):
    return sqlite3.connect(
        path.resolve().as_uri() + "?mode=" + mode, uri=True, timeout=60
    )


def require_ok(db, label):
    result = db.execute("PRAGMA quick_check").fetchall()
    if result != [("ok",)]:
        raise ValueError(f"{label} failed SQLite quick_check: {result[:3]}")


def valid_text(text):
    if not isinstance(text, str) or not text.strip():
        return False
    replacement = text.count("\ufffd")
    return replacement < 8 or replacement * 10 < len(text)


def export_results(source, bundle):
    tally = collections.Counter()
    # Reserve the name without replacing an existing export.
    with bundle.open("xb"):
        pass
    try:
        with contextlib.closing(connection(source, "ro")) as db, contextlib.closing(
            connection(bundle, "rw")
        ) as out, out:
            db.execute("BEGIN")
            out.execute(f"PRAGMA application_id={BUNDLE_ID}")
            out.execute("PRAGMA user_version=1")
            out.execute("""
                CREATE TABLE results (
                    sha256 TEXT NOT NULL, size_bytes INTEGER NOT NULL,
                    kind TEXT NOT NULL, engine_name TEXT NOT NULL,
                    engine_version TEXT NOT NULL, markdown TEXT NOT NULL,
                    completed_at_ms INTEGER,
                    PRIMARY KEY(sha256, kind)
                )
            """)
            rows = db.execute("""
                SELECT f.sha256, f.size_bytes, c.conversion_type, c.engine_name,
                       c.engine_version, c.markdown_text, c.completed_at_ms
                FROM attachment_conversions c JOIN attachment_files f ON f.id=c.attachment_file_id
                WHERE c.status='completed' AND c.conversion_type IN ('markitdown','ocr')
                ORDER BY c.completed_at_ms DESC, c.id DESC
            """)
            for sha, size, kind, name, version, markdown, completed in rows:
                if not HASH.fullmatch(sha) or size < 0 or not valid_text(markdown):
                    tally["skipped_empty_or_corrupt"] += 1
                    continue
                out.execute("""
                    INSERT INTO results VALUES (?, ?, ?, ?, ?, ?, ?)
                    ON CONFLICT(sha256,kind) DO NOTHING
                """, (sha.lower(), size, kind, name, version, markdown, completed))
            require_ok(out, "Export")
            for kind, count in out.execute("SELECT kind,COUNT(*) FROM results GROUP BY kind"):
                tally[f"exported_{kind}"] = count
    except BaseException:
        bundle.unlink()
        raise
    return tally


def create_backup(target, backup):
    backup.parent.mkdir(parents=True, exist_ok=True)
    with backup.open("xb"):
        pass
    try:
        with contextlib.closing(connection(target, "ro")) as src, contextlib.closing(
            connection(backup, "rw")
        ) as dst:
            src.backup(dst, pages=4096, sleep=0.1)
            require_ok(dst, "Backup")
    except BaseException:
        backup.unlink()
        raise
    print(f"BACKUP_VERIFIED {backup}", flush=True)


def plan_import(db, package):
    files = {}
    for file_id, sha, size in db.execute("""
        SELECT f.id, f.sha256, f.size_bytes FROM attachment_files f
        WHERE EXISTS(SELECT 1 FROM email_attachments a WHERE a.attachment_file_id=f.id AND a.is_inline=0)
    """):
        key = (sha.lower(), size)
        if key in files:
            raise ValueError("Destination has duplicate attachment fingerprints")
        files[key] = file_id

    healthy = {
        (file_id, kind)
        for file_id, kind, markdown in db.execute("""
            SELECT attachment_file_id, conversion_type, markdown_text
            FROM attachment_conversions
            WHERE status='completed' AND conversion_type IN ('markitdown','ocr')
        """)
        if valid_text(markdown)
    }
    tally = collections.Counter()
    plan = []
    for row_id, sha, size, kind, engine, version, markdown in package.execute("""
        SELECT rowid, sha256, size_bytes, kind, engine_name, engine_version, markdown FROM results
    """):
        if (not isinstance(sha, str) or not HASH.fullmatch(sha) or type(size) is not int or size < 0
                or kind not in TYPES or not isinstance(engine, str) or not engine
                or not isinstance(version, str) or not version or not valid_text(markdown)):
            tally["skipped_invalid_export"] += 1
            continue
        file_id = files.get((sha.lower(), size))
        if file_id is None:
            tally["unmatched_results"] += 1
        elif (file_id, kind) in healthy:
            tally["kept_destination_results"] += 1
        else:
            plan.append((file_id, row_id))
            tally[f"to_import_{kind}"] += 1
    tally["affected_attachments"] = len({row[0] for row in plan})
    return plan, tally


def write_results(db, package, plan):
    now = int(time.time() * 1000)

    def conversions():
        for file_id, row_id in plan:
            kind, engine, version, markdown = package.execute("""
                SELECT kind,engine_name,engine_version,markdown FROM results WHERE rowid=?
            """, (row_id,)).fetchone()
            yield file_id, kind, engine, version, markdown, now

    db.executemany("""
        INSERT INTO attachment_conversions(
            attachment_file_id, conversion_type, engine_name, engine_version,
            status, markdown_text, completed_at_ms)
        VALUES (?, ?, ?, ?, 'completed', ?, ?)
        ON CONFLICT(attachment_file_id, conversion_type, engine_version) DO UPDATE SET
            engine_name=excluded.engine_name, status='completed',
            markdown_text=excluded.markdown_text, completed_at_ms=excluded.completed_at_ms,
            error_code=NULL, error_summary=NULL
    """, conversions())
    files = sorted({(row[0],) for row in plan})
    db.executemany("""
        UPDATE email_attachments SET extract_status='completed',retry_count=0,next_attempt_at_ms=NULL
        WHERE attachment_file_id=? AND is_inline=0
    """, files)
    # Use the same document selection and local row ID as the application.
    db.executemany("""
        INSERT OR REPLACE INTO attachments_fts(rowid,file_name,mime_type,body)
        SELECT f.id, COALESCE((SELECT group_concat(a.original_filename,' ')
                               FROM email_attachments a WHERE a.attachment_file_id=f.id),''),
               COALESCE(f.detected_mime_type,''),
               COALESCE((SELECT c.markdown_text FROM attachment_conversions c
                         WHERE c.attachment_file_id=f.id AND c.status='completed'
                         ORDER BY CASE WHEN c.conversion_type='ocr' THEN 0 ELSE 1 END,
                                  c.completed_at_ms DESC,c.id DESC LIMIT 1),'')
        FROM attachment_files f WHERE f.id=?
    """, files)


def import_results(target, bundle, apply, backup):
    with contextlib.closing(connection(bundle, "ro")) as package:
        package.execute("BEGIN")
        if (package.execute("PRAGMA application_id").fetchone()[0] != BUNDLE_ID
                or package.execute("PRAGMA user_version").fetchone()[0] != 1):
            raise ValueError("Unrecognized transfer bundle")
        require_ok(package, "Transfer bundle")
        with contextlib.closing(connection(target, "rw" if apply else "ro")) as db, db:
            db.execute("PRAGMA foreign_keys=ON")
            db.execute("BEGIN IMMEDIATE" if apply else "BEGIN")
            plan, tally = plan_import(db, package)
            for key, count in sorted(tally.items()):
                print(f"{key}: {count}", flush=True)
            if not apply or not plan:
                print("DRY_RUN" if not apply else "NO_CHANGES")
                return
            # The write reservation keeps the destination snapshot stable during backup.
            create_backup(target, backup)
            before_fk = set(db.execute("PRAGMA foreign_key_check"))
            write_results(db, package, plan)
            require_ok(db, "Destination")
            if set(db.execute("PRAGMA foreign_key_check")) - before_fk:
                raise ValueError("Import introduced foreign-key violations")
            db.execute("INSERT INTO attachments_fts(attachments_fts) VALUES('integrity-check')")
            db.commit()
            print(f"IMPORT_COMMITTED {len(plan)}", flush=True)
            if before_fk:
                print(f"PREEXISTING_FOREIGN_KEY_VIOLATIONS {len(before_fk)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    export = sub.add_parser("export")
    export.add_argument("source", type=Path)
    export.add_argument("bundle", type=Path)
    load = sub.add_parser("import")
    load.add_argument("target", type=Path)
    load.add_argument("bundle", type=Path)
    load.add_argument("--apply", action="store_true", help="Back up and import. Default: read-only preview.")
    load.add_argument("--backup", type=Path)
    args = parser.parse_args()
    if args.command == "export":
        for key, count in sorted(export_results(args.source, args.bundle).items()):
            print(f"{key}: {count}")
        print(f"EXPORT_READY {args.bundle}")
    else:
        stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
        backup = args.backup or args.target.parent / "Backups" / f"before-text-import-{stamp}.db"
        import_results(args.target, args.bundle, args.apply, backup)


if __name__ == "__main__":
    try:
        main()
    except (OSError, sqlite3.Error, ValueError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        sys.exit(1)

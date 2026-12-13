"""Extract the application files from the verified LibreOffice Windows MSI."""
import ctypes
from ctypes import wintypes
from contextlib import closing, contextmanager
from functools import cache
import os
from pathlib import Path
import shutil
import subprocess
import sys

msi = ctypes.WinDLL("msi")
NO_MORE_ITEMS = 259

def check(result):
    if result:
        raise ctypes.WinError(result)

@contextmanager
def handle():
    value = wintypes.UINT()
    try:
        yield value
    finally:
        if value.value:
            msi.MsiCloseHandle(value)

def records(database, query):
    with handle() as view:
        check(msi.MsiDatabaseOpenViewW(database, ctypes.c_wchar_p(query), ctypes.byref(view)))
        check(msi.MsiViewExecute(view, 0))
        while True:
            with handle() as record:
                result = msi.MsiViewFetch(view, ctypes.byref(record))
                if result == NO_MORE_ITEMS:
                    return
                check(result)
                yield record

def string(record, field):
    value = ctypes.create_unicode_buffer(2048)
    length = wintypes.DWORD(len(value))
    check(msi.MsiRecordGetStringW(record, field, value, ctypes.byref(length)))
    return value.value

def rows(database, query, columns):
    return [tuple(string(record, column) for column in range(1, columns + 1))
            for record in records(database, query)]

def filename(value):
    name = value.split("|")[-1]
    if not name or name in {".", ".."} or name.endswith((".", " ")) or any(c in name for c in ':\\/'):
        raise ValueError(f"Invalid MSI file name: {name}")
    return name

def extract(database, target):
    directories = {key: (parent, name.split(":")[0])
                   for key, parent, name in rows(database, "SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`", 3)}
    components = dict(rows(database, "SELECT `Component`,`Directory_` FROM `Component`", 2))

    @cache
    def application_directory(key):
        if key == "INSTALLLOCATION":
            return target
        parent, name = directories[key]
        if not parent:
            return None
        directory = application_directory(parent)
        return directory / filename(name) if directory is not None and name != "." else directory

    files = {}
    for key, component, name in rows(database, "SELECT `File`,`Component_`,`FileName` FROM `File`", 3):
        directory_key = components[component]
        directory = application_directory(directory_key)
        # Keep the x64 C++ runtime from the MSI beside LibreOffice itself.
        if directory_key.startswith("System64Folder.") and "_amd64." in key:
            directory = target / "program"
        if directory is not None:
            files[filename(key).casefold()] = directory / filename(name)

    scratch = target.parent / "cabinet"
    scratch.mkdir()
    cabinet = scratch / "payload.cab"
    expanded = scratch / "files"
    expanded.mkdir()
    expand = Path(os.environ["SystemRoot"]) / "System32" / "expand.exe"
    media = rows(database, "SELECT `Cabinet` FROM `Media` ORDER BY `DiskId`", 1)
    for (name,) in media:
        if not name.startswith("#"):
            raise ValueError("LibreOffice MSI requires an external cabinet")
        name = filename(name[1:])
        if "'" in name:
            raise ValueError("Invalid MSI cabinet name")
        with closing(records(database, f"SELECT `Data` FROM `_Streams` WHERE `Name` = '{name}'")) as stream:
            record = next(stream)
            buffer = ctypes.create_string_buffer(1024 * 1024)
            with cabinet.open("wb") as output:
                while True:
                    length = wintypes.DWORD(len(buffer))
                    check(msi.MsiRecordReadStream(record, 1, buffer, ctypes.byref(length)))
                    if not length.value:
                        break
                    output.write(buffer.raw[:length.value])

        result = subprocess.run([expand, "-F:*", cabinet, expanded], capture_output=True)
        if result.returncode:
            raise RuntimeError(f"Cabinet extraction failed ({result.returncode})")
        for source in expanded.iterdir():
            destination = files.pop(source.name.casefold(), None)
            if destination is None:
                source.unlink()
                continue
            destination.parent.mkdir(parents=True, exist_ok=True)
            if destination.exists():
                raise FileExistsError(destination)
            source.replace(destination)
        cabinet.unlink()
    shutil.rmtree(scratch)
    if files:
        raise RuntimeError(f"LibreOffice MSI is missing {len(files)} application files")

def main():
    source, target = map(Path, sys.argv[1:])
    with handle() as database:
        check(msi.MsiOpenDatabaseW(ctypes.c_wchar_p(str(source)), None, ctypes.byref(database)))
        extract(database, target)

if __name__ == "__main__":
    main()

"""The database steps of ci_update.ps1: seed, show, save and compare. Test rig only."""
import hashlib
import json
import math
import os
import sqlite3
import sys


# The one row that a compact recording has in Samples, for versions that can't read its chunks.
MARKER = "Update DAQiFi to see this recording"


def sessions(db):
    """Each recording: name, start, samples, chunks, and a hash of its rows, chunks and channels."""
    tables = {r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
    found = {}
    for sid, name, start in db.execute("SELECT ID, Name, SessionStart FROM Sessions ORDER BY ID"):
        digest = hashlib.sha256()
        rows = 0
        for row in db.execute("SELECT ChannelName, TimestampTicks, Value FROM Samples "
                              "WHERE LoggingSessionID=? ORDER BY ID", (sid,)):
            digest.update(repr(row).encode())
            rows += row[0] != MARKER
        chunks = 0
        if "SampleChunks" in tables:
            for table in ("ChunkedChannels", "SampleChunks"):
                for row in db.execute(f"SELECT * FROM {table} WHERE LoggingSessionID=? ORDER BY ID", (sid,)):
                    digest.update(repr(row).encode())
                    chunks += table == "SampleChunks"
        found[str(sid)] = [name, str(start), rows, chunks, digest.hexdigest()]
    return found


def main():
    step, path = sys.argv[1], sys.argv[2]
    saved = os.path.join(os.path.dirname(path), "before-update.json")
    db = sqlite3.connect(path)
    if step == "seed":
        start = 639_000_000_000_000_000
        db.execute("INSERT INTO Sessions (ID, Name, SessionStart, Status, SampleCount) "
                   "VALUES (1, 'Made in the old version', '2026-12-01 10:00:00', "
                   "0, 6000)")
        db.executemany(
            "INSERT INTO Samples (LoggingSessionID, ChannelName, DeviceName, DeviceSerialNo, Color, "
            "Type, TimestampTicks, Value) VALUES (1, ?, 'Test board', '1', '#FFD32F2F', 1, ?, ?)",
            [(f"AI{c}", start + i * 100_000, c + math.sin(i / 50)) for i in range(3000) for c in (0, 1)])
        db.commit()
    now = sessions(db)
    if db.execute("PRAGMA integrity_check").fetchone()[0] != "ok":
        sys.exit("the database is damaged")
    db.close()
    for sid, row in now.items():
        print(f"recording {sid}: {row[0]}, {row[1]}, {row[2]} rows, {row[3]} chunks, {row[4][:12]}")
    if not now:
        sys.exit("no recording in the database")
    if step == "save":
        with open(saved, "w", encoding="utf-8") as file:
            json.dump(now, file)
    if step == "compare":
        with open(saved, encoding="utf-8") as file:
            before = json.load(file)
        for sid, row in before.items():
            if now.get(sid) != row:
                sys.exit(f"recording {sid} changed in the update: {row} is now {now.get(sid)}")
        if not any(row[2] or row[3] for sid, row in now.items() if sid not in before):
            sys.exit("the recording made after the update is missing or empty")
        print("old recordings unchanged, the new one is there")


if __name__ == "__main__":
    main()

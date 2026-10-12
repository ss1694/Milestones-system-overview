"""Generates made-up demo snapshots at full scale: 6 management servers, 200 recording servers, 13,000 cameras.

Not real customer data. Run from the repo root:  python3 tools/generate_demo_data.py
Writes demo-data/snapshot-*.json.gz. The latest snapshot matches the Base44 draft's numbers
(13,000 cameras: 10,535 online, 1,271 unstable, 1,194 offline). Earlier snapshots are made by
undoing a list of changes, so the change log shows new, removed, replaced, moved, offline,
back online and firmware updates.
"""
import copy, gzip, json, os, random, uuid
from datetime import datetime, timedelta, timezone

rng = random.Random(42)
TZ = timezone(timedelta(hours=2))
TIMES = [datetime(2026, 10, d, h, 0, tzinfo=TZ) for d, h in [(8, 6), (9, 6), (10, 6), (11, 6), (12, 6), (12, 12)]]
LATEST = TIMES[-1]
NS = uuid.UUID("6f1c2a52-6d0e-4a59-9a43-0b6f1d6a9c01")

def gid(*parts):
    return str(uuid.uuid5(NS, "/".join(map(str, parts))))

def iso(t):
    return t.isoformat()

SITES = ["Tunnel", "Verksted", "Parkeringsplass-Nord", "Bomstasjon", "Bru", "Rasteplass", "Kryss", "Port"]
MODELS = [  # model, mac prefix, firmware choices, resolution
    ("AXIS P1455-LE", "00:40:8C", ["10.12.199", "11.2.68"], "1920x1080"),
    ("AXIS Q1786-LE", "00:40:8C", ["10.12.199", "11.2.68"], "2688x1512"),
    ("AXIS M3106-L Mk II", "AC:CC:8E", ["9.80.3", "10.12.199"], "2304x1728"),
    ("Bosch DINION 5100i", "00:07:5F", ["8.71.0066", "9.10.0012"], "2688x1520"),
    ("Bosch FLEXIDOME 5100i", "00:07:5F", ["8.71.0066", "9.10.0012"], "1920x1080"),
    ("Hanwha XNO-6080R", "00:09:18", ["2.10.03", "2.21.01"], "1920x1080"),
    ("Hanwha PNO-A9081R", "00:09:18", ["2.10.03", "2.21.01"], "3840x2160"),
]

def metrics(warn=False):
    vals = [round(rng.uniform(8, 72), 1) for _ in range(3)]
    if warn:
        vals[rng.randrange(3)] = round(rng.uniform(86, 98), 1)
    return vals

# ---- management servers
mgmts = []
for i in range(1, 7):
    old = i >= 5
    cpu, ram, disk = metrics(warn=(i == 3))
    mgmts.append(dict(
        id=gid("mgmt", i), name=f"MGMT-{i:02}", version="2022 R2" if old else "2023 R3", online=True,
        hostName=f"mgmt{i:02}.demo.local", ipAddress=f"10.10.{i}.10",
        windowsVersion="Windows Server 2019 Standard" if old else "Windows Server 2022 Standard",
        bootTime=iso(LATEST - timedelta(days=rng.randint(3, 120), minutes=rng.randint(0, 1400))),
        cpu=cpu, ram=ram, disk=disk))

# ---- recording servers: REC-001..REC-200, in blocks of ~34 per management server
recs = []
SPECIAL = {12, 20, 21, 31, 61, 88, 118, 133, 150, 172, 200}  # recording servers the history below uses
offline_recs = {47} | set(rng.sample([n for n in range(1, 200) if n not in SPECIAL | {47}], 15))
warn_recs = set(rng.sample([n for n in range(1, 201) if n not in offline_recs | SPECIAL], 28))
for n in range(1, 201):
    m = mgmts[min((n - 1) // 34, 5)]
    online = n not in offline_recs
    cpu, ram, disk = metrics(warn=n in warn_recs) if online else (None, None, None)
    old = m["version"] == "2022 R2"
    recs.append(dict(
        id=gid("rec", n), name=f"REC-{n:03}", managementServerId=m["id"], online=online,
        hostName=f"rec{n:03}.demo.local", ipAddress=f"10.{20 + mgmts.index(m)}.{n}.5",
        windowsVersion="Windows Server 2019 Standard" if old else "Windows Server 2022 Standard",
        version=m["version"], devicePack="9.5" if old else "10.1", legacyPack="1.8" if old else "2.0",
        bootTime=iso(LATEST - timedelta(days=rng.randint(1, 90), minutes=rng.randint(0, 1400))),
        cpu=cpu, ram=ram, disk=disk))
rec_by_name = {r["name"]: r for r in recs}

# ---- cameras: 65 per recording server
cams = []
counter = 0
def new_camera(rec, idx, name=None, key=None):
    global counter
    counter += 1
    model, mac, fw, res = rng.choice(MODELS)
    m_index = next(i for i, m in enumerate(mgmts) if m["id"] == rec["managementServerId"])
    return dict(
        id=gid("cam", key or counter), name=name or f"CAM-{SITES[(counter // 7) % len(SITES)]}-{counter:05}",
        recordingServerId=rec["id"], managementServerId=rec["managementServerId"], online=True,
        model=model, ipAddress=f"10.{40 + m_index}.{int(rec['name'][4:])}.{idx + 10}",
        macAddress=mac + ":" + ":".join(f"{rng.randrange(256):02X}" for _ in range(3)),
        firmware=fw[1] if rng.random() < .7 else fw[0], status="online", resolution=res)

for rec in recs:
    for i in range(65):
        cams.append(new_camera(rec, i))

# status in the latest snapshot: exactly 1,194 offline and 1,271 unstable
for c in cams:
    if c["recordingServerId"] in {r["id"] for r in recs if not r["online"]}:
        c["online"], c["status"] = False, "offline"
online_cams = [c for c in cams if c["online"]]
extra_offline = 1194 - sum(not c["online"] for c in cams)
for c in rng.sample(online_cams, extra_offline):
    c["online"], c["status"] = False, "offline"
for c in rng.sample([c for c in cams if c["online"]], 1271):
    c["status"] = "unstable"

latest = dict(takenAt=iso(LATEST), managementServers=mgmts, recordingServers=recs, cameras=cams)

# ---- history: each step says what changed AT that snapshot; we undo it to get the snapshot before.
def cams_of(snap, rec_name):
    rid = rec_by_name[rec_name]["id"]
    return [c for c in snap["cameras"] if c["recordingServerId"] == rid]

def find(snap, cid):
    return next(c for c in snap["cameras"] if c["id"] == cid)

def set_online(c, online):
    c["online"] = online
    c["status"] = "online" if online else "offline"

offline_now = [c["id"] for c in cams if not c["online"] and c["recordingServerId"] not in {r["id"] for r in recs if not r["online"]}]
online_now = [c["id"] for c in cams if c["online"]]
rng.shuffle(offline_now); rng.shuffle(online_now)

def undo_step5(s):  # 12 Oct 12:00: 5 cameras went offline, 3 came back, 1 new camera
    for cid in offline_now[:5]: set_online(find(s, cid), True)
    for cid in online_now[:3]: set_online(find(s, cid), False)
    s["cameras"] = [c for c in s["cameras"] if c["id"] != added_late["id"]]

def undo_step4(s):  # 12 Oct 06:00: REC-200 added with its cameras; 25 offline, 10 back online
    rid = rec_by_name["REC-200"]["id"]
    s["recordingServers"] = [r for r in s["recordingServers"] if r["id"] != rid]
    s["cameras"] = [c for c in s["cameras"] if c["recordingServerId"] != rid]
    for cid in offline_now[5:30]: set_online(find(s, cid), True)
    for cid in online_now[3:13]: set_online(find(s, cid), False)

def undo_step3(s):  # 11 Oct: REC-133 back online after a reboot; a camera moved; firmware on REC-088
    r = next(r for r in s["recordingServers"] if r["name"] == "REC-133")
    r.update(online=False, cpu=None, ram=None, disk=None, bootTime=iso(TIMES[0] - timedelta(days=40)))
    for c in cams_of(s, "REC-133"): set_online(c, False)
    moved = find(s, moved_id)
    moved["recordingServerId"] = rec_by_name["REC-020"]["id"]
    for c in cams_of(s, "REC-088")[:12]:
        model = next(m for m in MODELS if m[0] == c["model"])
        c["firmware"] = model[2][0]

def undo_step2(s):  # 10 Oct: 3 cameras replaced, 2 new on REC-012, 1 removed from REC-150
    for old, new in replaced:
        s["cameras"] = [c for c in s["cameras"] if c["id"] != new["id"]] + [old]
    ids = {c["id"] for c in added_012}
    s["cameras"] = [c for c in s["cameras"] if c["id"] not in ids] + [removed_150]

def undo_step1(s):  # 9 Oct: REC-047 went offline with its cameras
    r = next(r for r in s["recordingServers"] if r["name"] == "REC-047")
    r.update(online=True, cpu=41.2, ram=55.0, disk=63.4)
    for c in cams_of(s, "REC-047"): set_online(c, True)

# prepare the objects the steps refer to
added_late = new_camera(rec_by_name["REC-061"], 65, key="late-1")
cams.append(added_late)
special_ids = {r["id"] for r in recs if int(r["name"][4:]) in SPECIAL}
def removable():
    return [c for c in cams if c["online"] and c["status"] == "online" and c["recordingServerId"] not in special_ids]
cams.remove(rng.choice(removable()))  # keep 13,000
# REC-133 must be online in the latest snapshot (it came back on 11 Oct)
assert next(r for r in recs if r["name"] == "REC-133")["online"]
moved_id = cams_of(latest, "REC-021")[0]["id"]
added_012 = [new_camera(rec_by_name["REC-012"], 65 + i, key=f"012-{i}") for i in range(2)]
cams.extend(added_012)
for c in rng.sample(removable(), 2):
    cams.remove(c)
replaced = []
for rec_name in ["REC-031", "REC-118", "REC-172"]:
    old = next(c for c in cams_of(latest, rec_name) if c["online"])
    new = new_camera(rec_by_name[rec_name], 70, name=old["name"], key=f"repl-{rec_name}")
    new["status"] = "online"
    cams[cams.index(old)] = new
    replaced.append((old, new))
removed_150 = new_camera(rec_by_name["REC-150"], 66, key="removed-150")
offline_now = [cid for cid in offline_now if cid in {c["id"] for c in cams}]
online_now = [cid for cid in online_now if cid in {c["id"] for c in cams} and cid not in {c["id"] for c in cams_of(latest, "REC-200")}]
assert len(cams) == 13000, len(cams)

snaps = [latest]
for t, undo in zip(reversed(TIMES[:-1]), [undo_step5, undo_step4, undo_step3, undo_step2, undo_step1]):
    prev = copy.deepcopy(snaps[0])
    undo(prev)
    prev["takenAt"] = iso(t)
    for s in prev["managementServers"] + prev["recordingServers"]:  # resource use moves a little between runs
        for k in ("cpu", "ram", "disk"):
            if s[k] is not None and s[k] < 80:
                s[k] = round(min(79.9, max(3, s[k] + rng.uniform(-6, 6))), 1)
    snaps.insert(0, prev)

out = os.path.join(os.path.dirname(__file__), "..", "demo-data")
os.makedirs(out, exist_ok=True)
for f in os.listdir(out):
    if f.startswith("snapshot-"): os.remove(os.path.join(out, f))
for s in snaps:
    t = datetime.fromisoformat(s["takenAt"])
    with gzip.open(os.path.join(out, f"snapshot-{t:%Y-%m-%d-%H%M}.json.gz"), "wt", encoding="utf-8") as f:
        json.dump(s, f, ensure_ascii=False, separators=(",", ":"))
    st = [c["online"] and c["status"] != "unstable" for c in s["cameras"]]
    print(t, len(s["recordingServers"]), "rec", len(s["cameras"]), "cams",
          sum(1 for c in s["cameras"] if not c["online"]), "offline",
          sum(1 for c in s["cameras"] if c["online"] and c["status"] == "unstable"), "unstable")

"""Compare per-tick Player traces and summarize seven individual timing runs."""
import csv
import hashlib
import json
import base64
import statistics
import sys
from pathlib import Path
from report import compare

root = Path(__file__).resolve().parent
folder = Path(sys.argv[1]).resolve() if len(sys.argv)>1 else root/"Release"
errors=[]
summary=[]
cases = {line.split(",")[0] for line in (root/"Baseline/01.trace").read_text().splitlines()}
for sample in (root/"Examples").glob("*/*.json"):
    doc=json.loads(sample.read_text(encoding="utf-8"))
    digest=doc.pop("payloadHash")
    body=json.dumps(doc,ensure_ascii=False,sort_keys=True,separators=(",",":")).encode("utf-8")
    if hashlib.sha256(body).hexdigest()!=digest or doc["kind"]!=sample.parent.name:
        errors.append(f"{sample} cache hash or type mismatch")
    if doc["kind"]=="LUT":
        lut=doc["payload"]
        bits={"AND":8,"XOR":6}.get(sample.stem)
        if bits is not None and (lut["delayTicks"]!=1 or base64.b64decode(lut["values"])!=bytes([bits])):
            errors.append(f"{sample} invalid binary table or delay")
for line in (folder/"inputs.sha256").read_text(encoding="utf-8-sig").splitlines():
    expected_hash,name=line.split(" ",1)
    chip=root.parent/"TestData/Projects/MainTest/Chips"/Path(name).name
    if not chip.is_file() or hashlib.sha256(chip.read_bytes()).hexdigest()!=expected_hash:
        errors.append(f"MainTest chip changed: {chip.name}")
required = {f"0{s}{suffix}.trace" for s in range(3,8) for suffix in ("","-snapshot")}
for required_file in ("synthetic.csv","realtime.csv","publication.csv","checks.txt","stress.txt",
                      "time.csv","cache.csv","replay.csv","audit.txt","instrumentation.txt"):
    if not (folder/required_file).is_file():
        errors.append(f"missing {required_file}")
for missing in sorted(required - {trace.name for trace in folder.glob("*.trace")}):
    errors.append(f"{missing} missing")
for source in (root/"Timing", root/"Compiler", folder):
    if (source/"inputs.sha256").read_text() != (root/"Baseline/inputs.sha256").read_text():
        errors.append(f"{source} input hashes changed")
if (root/"Timing/02.trace").read_text() != (root/"Baseline/01.trace").read_text():
    errors.append("Timing/02 diverged from Baseline")
if (folder/"burst.txt").read_text().strip() != "Burst=True Live=0 Trees=0 Calendars=0":
    errors.append("Burst did not run or native resources remain live")
for trace in sorted(folder.glob("*.trace")):
    snapshot=trace.stem.endswith("-snapshot")
    ref = root/("Compiler/01-snapshot.trace" if snapshot else "Baseline/01.trace")
    expected=ref.read_text().splitlines()
    actual=trace.read_text().splitlines()
    if expected!=actual:
        i=next((j for j,pair in enumerate(zip(expected,actual)) if pair[0]!=pair[1]),min(len(expected),len(actual)))
        errors.append(f"{trace.name} seed=1 rules=4 row={i+1} expected={expected[i:i+1]} actual={actual[i:i+1]}")
    print(trace.name, len(actual), hashlib.sha256(trace.read_bytes()).hexdigest())
    with trace.with_suffix(".csv").open(newline="") as src:
        samples={}
        for rec in csv.DictReader(src):
            samples.setdefault(rec['chip'],[]).append(rec)
    if set(samples)!=cases:
        errors.append(f"{trace.stem} unexpected chip set")
    for name, rows in samples.items():
        if sorted(int(row['run']) for row in rows)!=list(range(7)) or any(int(row['gc_bytes'])>0 for row in rows):
            errors.append(f"{trace.stem} {name} repetitions/GC")
        summary.append([trace.stem, name]+[statistics.median(float(r[k]) for r in rows)
            for k in ('tps','p50_us','p95_us','p99_us','gc_bytes')])
if not summary:
    errors.append("no measured traces")
if (folder/"synthetic.csv").exists():
    groups = {}
    with (folder/"synthetic.csv").open(newline="") as src:
        for row in csv.DictReader(src):
            key = (row["depth"],row["permuted"],row["activity"])
            groups.setdefault(key,[]).append(row)
    if set(groups)!={(str(d),str(p),str(a)) for d in (1,8,32) for p in (True,False) for a in (0,1,10,50,100)}:
        errors.append("incomplete synthetic matrix")
    for key, rows in groups.items():
        if (len({r["hash"] for r in rows})!=1 or any(int(r["gc_bytes"])>0 for r in rows)
                or len(rows)!=14 or {(r["pack"], r["run"]) for r in rows}!={(str(p),str(i)) for p in (True,False) for i in range(7)}):
            errors.append(f"synthetic mismatch, GC or missing runs: {key}")
profile=folder/"allocations.csv"
if profile.exists():
    with profile.open(newline="") as src:
        reader=csv.DictReader(src)
        control=next(reader)
        hot=list(reader)
    if control["model"]!="control" or int(control["allocations"])!=3:
        errors.append("GC.Alloc control failed")
    expected={(m,c,i) for m in ("SimpleDLS","Snapshot") for c in cases for i in range(7)}
    if (len(hot)!=len(expected)
            or {(r["model"],r["chip"],int(r["run"])) for r in hot}!=expected
            or any(int(r["allocations"]) for r in hot)
            or sum(int(r["ticks"]) for r in hot)!=206080):
        errors.append("GC.Alloc samples missing or nonzero")
    print("GC.Alloc control",control["allocations"],"measured ticks",sum(int(r["ticks"]) for r in hot))
else:
    errors.append("missing separate Development Player allocations.csv")
if (folder/"realtime.csv").exists():
    with (folder/"realtime.csv").open(newline="") as src:
        last = list(csv.DictReader(src))[-1]
    elapsed = float(last["elapsed_s"])
    if elapsed<60:
        errors.append("short Real Time trial")
    print(f"Real Time {int(last['tick'])/elapsed:.2f} TPS, {last['missed_60Hz']} missed polls")
if (folder/"publication.csv").is_file():
    with (folder/"publication.csv").open(newline="") as src:
        samples = list(csv.DictReader(src))
    expected={(m,c,i) for m in ("SimpleDLS","Snapshot") for c in cases for i in range(7)}
    if len(samples)!=len(expected) or {(s['model'],s['chip'],int(s['run'])) for s in samples}!=expected:
        errors.append("incomplete UI publication matrix")
with (folder/"summary.csv").open("w",newline="") as dest:
    writer=csv.writer(dest)
    writer.writerow(['stage','chip','median_tps','median_p50_us','median_p95_us','median_p99_us','median_gc_bytes'])
    writer.writerows(summary)
if errors:
    raise SystemExit("\n".join(errors))
compare(folder)
print("Trace, repetition and GC checks passed.")

"""Make sweep cases on Omar's dev API (127.0.0.1:5001, local database), never the test copy (5041), and save their
LaTeX zips. Usage: export-cases.py OUTDIR CASE..."""
import io, json, os, sys, zipfile
sys.path.insert(0, os.environ.get("SWEEP_DIR", os.path.expanduser("~/workspace/lilia/lilia-docs/ops/sweep")))
import run
run.API = "http://127.0.0.1:5001/api"
assert "5041" not in run.API
out = sys.argv[1]
cases = {c["id"]: c for c in json.load(open(run.PLAN))["cases"]}
for cid in sys.argv[2:]:
    person = f"e1-{cid.lower()}"
    did = run.create(cases[cid], person)
    st, _, b, took = run.request("GET", f"documents/{did}/export/latex?mode=zip", person, raw=True, timeout=120)
    print(cid, did, st, len(b), f"{took:.1f}s")
    if st == 200:
        d = os.path.join(out, cid)
        os.makedirs(d, exist_ok=True)
        zipfile.ZipFile(io.BytesIO(b)).extractall(d)
        print(sorted(os.listdir(d)))

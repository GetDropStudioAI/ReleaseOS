#!/usr/bin/env python3
"""Verifies the audit hash chain of a ReleaseOS database file (REOS-114), from the file alone: no app, no .NET.

  python3 tools/verify_audit_chain.py data/releasemgmt.db            # every chain
  python3 tools/verify_audit_chain.py copy.db --chain default        # one workspace's chain ('*' = the host-wide rows)

Each workspace's audit rows (and, apart, the host-wide rows whose WorkspaceId is NULL) form a chain in Id order:
    Hash = SHA-256( PrevHash + "\\n" + Canonical(row) ),  the first row's PrevHash being 64 zeros.
Canonical(row) is the version line "ReleaseOS.Audit.v1", then the row's Id, OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, BeforeJson, AfterJson
and WorkspaceId, each as "<utf-8 byte length>:<value>" or "-" for NULL, all joined by line feeds. The app seals new rows right after they are written (src/ReleaseMgmt.Domain/Services/AuditChain.cs);
this script repeats the check and names the FIRST row at which a chain stops verifying: a row that was changed, a row after one that was removed or inserted behind the chain, or
rows removed from the end (the chain's head, AuditChainHeads, remembers where it ended). Rows written but not yet sealed ("pending") are not a failure.

Anchors (REOS-238). The chain alone cannot tell a rewrite from the original when the writer recomputes every hash and the stored head. The app therefore publishes each sealed head, on a schedule,
as a line of an anchor log OUTSIDE the database (<Backup:Directory>/audit-anchors/audit-anchors.jsonl, and optionally a second copy in Audit:Anchor:SinkDirectory), signed with HMAC-SHA256 under a key
that is not in the database. Give the file with --anchors and the script also checks that the database still contains every anchored head with the anchored hash (a rewritten and re-sealed row, rows cut
from the end and a removed chain all fail), that each chain's anchors are numbered 1, 2, 3 ... and link to one another (an anchor removed, repeated or replayed fails), and that a chain meant to be gone
(a Retired record) is gone. Signatures are checked when --key-file names a file with the key(s) as hex, one per line (the operator exports them from the key store); without it the structure and the
database are still checked, but a forged line is not noticed. Pass --anchors twice to compare the two copies: one that is shorter or differs from the other is reported.
  python3 tools/verify_audit_chain.py copy.db --anchors data/backups/audit-anchors/audit-anchors.jsonl [--anchors /mnt/locked/audit-anchors.jsonl] [--key-file anchor.keys]
The signed text of an anchor is "ReleaseOS.AuditAnchor.v1", chain, seq, kind, headId, headHash, sealedCount, at, prevMac, kid joined by line feeds.

Exit code 0: every chain verifies. 1: one does not (the first bad row is printed). 2: the file cannot be read.
The database is opened read-only.
"""
import argparse, hashlib, hmac, json, sqlite3, sys

GENESIS = "0" * 64
VERSION = "ReleaseOS.Audit.v1"
HOST = "*"


def _field(v):
    return "-" if v is None else f"{len(str(v).encode('utf-8'))}:{v}"


def canonical(row_id, occurred_at, actor, train, entity_type, entity_id, action, before, after, workspace):
    return "\n".join([VERSION, _field(row_id), _field(occurred_at), _field(actor), _field(train), _field(entity_type), _field(entity_id), _field(action), _field(before), _field(after), _field(workspace)])


def chain_hash(prev, canon):
    return hashlib.sha256((prev + "\n" + canon).encode("utf-8")).hexdigest()


def verify_chain(db, chain):
    prev = GENESIS
    sealed = pending = last_sealed_id = 0
    last_hash = None
    first_unsealed = None
    bad = None
    where = "WorkspaceId IS NULL" if chain == HOST else "WorkspaceId = ?"
    args = () if chain == HOST else (chain,)
    for (rid, at, actor, train, etype, eid, action, before, after, ws, prev_hash, hash_) in db.execute(
            "SELECT Id, OccurredAt, ActorUserId, ReleaseTrainId, EntityType, EntityId, Action, BeforeJson, AfterJson, WorkspaceId, PrevHash, Hash "
            f"FROM AuditEvents WHERE {where} ORDER BY Id", args):
        if hash_ is None:
            pending += 1
            if first_unsealed is None:
                first_unsealed = rid
            continue
        if first_unsealed is not None and bad is None:
            bad = (first_unsealed, "This row was added behind the chain: rows after it were sealed first, so it is not part of the chain")
        if prev_hash != prev and bad is None:
            bad = (rid, "The previous hash does not match the row before it: a row before this one was changed, removed or inserted")
        computed = chain_hash(prev, canonical(rid, at, actor, train, etype, eid, action, before, after, ws))
        if computed != hash_ and bad is None:
            bad = (rid, "The content of this row does not match its hash: the row was altered")
        prev, last_hash, last_sealed_id = hash_, hash_, rid
        sealed += 1
    head = db.execute("SELECT LastId, LastHash FROM AuditChainHeads WHERE ChainId = ?", (chain,)).fetchone()
    if head is not None:
        head_id, head_hash = head
        if head_id > last_sealed_id and bad is None:
            bad = (head_id, f"The chain ends at row {head_id} but that row (or rows after row {last_sealed_id}) is missing: rows were removed from the end")
        elif head_id == last_sealed_id and head_hash != last_hash and bad is None:
            bad = (last_sealed_id, "The last sealed row does not match the chain's head")
        elif head_id < last_sealed_id and bad is None:
            bad = (head_id, "Rows were sealed beyond the chain's head: the head was changed")
    elif sealed > 0 and bad is None:
        bad = (last_sealed_id, "The chain's head record is missing")
    return {"chain": chain, "status": "Verified" if bad is None else "Failed", "sealed": sealed, "pending": pending, "first_bad": bad}


ANCHOR_FORMAT = "ReleaseOS.AuditAnchor.v1"


def anchor_canonical(a):
    return "\n".join([ANCHOR_FORMAT, a["chain"], str(a["seq"]), a["kind"], str(a["headId"]), a["headHash"], str(a["sealedCount"]), a["at"], a["prevMac"], a["kid"]])


def key_id(key):
    return hashlib.sha256(key).hexdigest()[:16]


def read_anchors(path):
    """(anchors in file order, problem or None). A final line cut short by a crash is ignored, as the app does."""
    out = []
    try:
        with open(path, encoding="utf-8") as f:
            text = f.read()
    except FileNotFoundError:
        return out, None
    lines = text.split("\n")
    clean = text == "" or text.endswith("\n")
    for i, line in enumerate(lines):
        if not line.strip():
            continue
        try:
            a = json.loads(line)
            for k in ("v", "chain", "seq", "kind", "headId", "headHash", "sealedCount", "at", "prevMac", "kid", "mac"):
                if k not in a:
                    raise ValueError(k)
            out.append(a)
        except ValueError:
            if i == len(lines) - 1 and not clean:
                continue
            return out, f"line {i + 1} of {path} is not an anchor"
    return out, None


def validate_anchors(chain_anchors, keys):
    prev = GENESIS
    for i, a in enumerate(chain_anchors):
        if a["seq"] != i + 1:
            return f"anchor {i + 1} of the chain has sequence number {a['seq']}: an anchor was removed, repeated or replayed"
        if a["prevMac"] != prev:
            return f"anchor {a['seq']} does not follow anchor {a['seq'] - 1}: the anchor log was cut or edited"
        if a["kind"] not in ("Head", "Retired"):
            return f"anchor {a['seq']} has an unknown kind"
        if a["kind"] == "Retired" and i != len(chain_anchors) - 1:
            return f"anchor {a['seq']} retires the chain but later anchors follow it"
        if keys is not None:
            key = keys.get(a["kid"])
            if key is None:
                return f"anchor {a['seq']} is signed with key {a['kid']}, which was not given"
            if not hmac.compare_digest(hmac.new(key, anchor_canonical(a).encode("utf-8"), hashlib.sha256).hexdigest(), a["mac"]):
                return f"anchor {a['seq']} does not carry a valid signature: it was forged or edited"
        prev = a["mac"]
    return None


def check_anchors(db, chain, sources, keys):
    """The anchor findings for one chain: None when fine (or nothing anchored), else the message."""
    mine = []
    for name, anchors, problem in sources:
        if problem:
            return f"the anchor log {name} cannot be read: {problem}"
        lst = [a for a in anchors if a["chain"] == chain]
        bad = validate_anchors(lst, keys)
        if bad:
            return f"the anchor log {name}: {bad}"
        mine.append((name, lst))
    longest = max(mine, key=lambda m: len(m[1]))
    for name, lst in mine:
        for i, a in enumerate(lst):
            if a["mac"] != longest[1][i]["mac"]:
                return f"the anchor logs {name} and {longest[0]} disagree at anchor {i + 1}"
        if len(lst) < len(longest[1]):
            return f"the anchor log {name} has {len(lst)} anchors for this chain but {longest[0]} has {len(longest[1])}: it was cut short or replaced by an older copy"
    allv = longest[1]
    if not allv:
        return None
    where = "WorkspaceId IS NULL" if chain == HOST else "WorkspaceId = ?"
    args = () if chain == HOST else (chain,)
    rows = db.execute(f"SELECT COUNT(*) FROM AuditEvents WHERE {where}", args).fetchone()[0]
    last = allv[-1]
    if last["kind"] == "Retired":
        return None if rows == 0 else "the chain was retired by a purge but rows of it exist again"
    if rows == 0:
        return f"the chain was anchored up to row {last['headId']} but has no rows now: the whole chain was removed"
    for a in allv:
        row = db.execute(f"SELECT Hash FROM AuditEvents WHERE Id = ? AND {where}", (a["headId"],) + args).fetchone()
        if row is None:
            return f"row {a['headId']}, anchored at {a['at']}, is missing from the chain: rows were removed"
        if row[0] != a["headHash"]:
            return f"row {a['headId']} no longer has the hash anchored at {a['at']}: the row or an earlier one was rewritten and the chain sealed again"
    return None


def load_keys(paths):
    keys = {}
    for p in paths:
        with open(p, encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if line:
                    k = bytes.fromhex(line)
                    keys[key_id(k)] = k
    return keys


def main(argv=None):
    ap = argparse.ArgumentParser(description="Verify the audit hash chain of a ReleaseOS database file.")
    ap.add_argument("database")
    ap.add_argument("--chain", help="one chain: a workspace id, or '*' for the host-wide rows")
    ap.add_argument("--anchors", action="append", default=[], help="an anchor log (audit-anchors.jsonl); repeat for a second copy")
    ap.add_argument("--key-file", action="append", default=[], help="a file with the anchor key(s) as hex, one per line: checks the signatures")
    a = ap.parse_args(argv)
    try:
        db = sqlite3.connect(f"file:{a.database}?mode=ro", uri=True)
        sources = [(p, *read_anchors(p)) for p in a.anchors]
        keys = load_keys(a.key_file) if a.key_file else None
        chains = [a.chain] if a.chain else sorted(set(
            [r[0] for r in db.execute("SELECT COALESCE(WorkspaceId, '*') FROM AuditEvents UNION SELECT ChainId FROM AuditChainHeads")]
            + [x["chain"] for _, lst, _ in sources for x in lst]))
        results = [verify_chain(db, c) for c in chains]
        anchor_results = {c: check_anchors(db, c, sources, keys) for c in chains} if sources else {}
    except sqlite3.Error as e:
        print(f"cannot read {a.database}: {e}", file=sys.stderr)
        return 2
    except (OSError, ValueError) as e:
        print(f"cannot read the anchors or keys: {e}", file=sys.stderr)
        return 2
    failed = False
    for r in results:
        name = "host-wide rows" if r["chain"] == HOST else r["chain"]
        if r["status"] == "Verified":
            print(f"{name}: verified, {r['sealed']} sealed rows, {r['pending']} pending")
        else:
            failed = True
            print(f"{name}: FAILED at row {r['first_bad'][0]}: {r['first_bad'][1]}")
        if sources:
            problem = anchor_results[r["chain"]]
            if problem:
                failed = True
                print(f"{name}: ANCHORS FAILED: {problem}")
            else:
                n = len([x for _, lst, _ in sources[:1] for x in lst if x["chain"] == r["chain"]])
                print(f"{name}: anchors verified ({n} anchors{', signatures checked' if keys is not None else ', signatures NOT checked: no --key-file'})")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

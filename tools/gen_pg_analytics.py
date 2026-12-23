#!/usr/bin/env python3
"""Generate the Postgres form of db/analytics.sql (REOS-198, the analytics port).

db/analytics.sql is the contract and stays SQLite SQL. This tool expands its fragments exactly as the API and the oracle do, then translates every
statement to Postgres and writes db/analytics.pg.sql in the same block format ("-- Mn title", "-- name: x", the statement), parameters spelled @name
(Npgsql's own style; the oracle turns them into psycopg2's %(name)s). The file is committed and embedded in the API; `--check` fails when it is stale
(CI runs it), so it cannot drift while other stories add metrics.

What is translated (every rule has a case in tests/reference/test_analytics_parity.py, which compares all 36 metrics with SQLite's figures):
  * julianday(x)            exact SQLite arithmetic: (epoch milliseconds + 210866760000000) / 86400000.0 in double precision
  * date(x), date(x,'+N days')   the first 10 characters; to_char(date + N) for the one modifier the file uses
  * strftime('%Y-%m', x)    to_char(CAST(x AS timestamp), 'YYYY-MM')   (the quarter label is written out in Postgres form)
  * instr -> strpos, json_extract(x,'$.k') -> (x::json ->> 'k'), json_each -> app_json_each (the schema's own helper)
  * round(x, n)             half away from zero on the decimal value, returned as double precision (SQLite round() is always REAL)
  * CAST(x AS INTEGER)      truncates a REAL (SQLite) instead of rounding it (Postgres); text goes straight to bigint
  * x / y -> x / NULLIF(y, 0) (SQLite answers NULL for a zero divisor, Postgres raises an error)
  * scalar max(a,b)/min(a,b) -> greatest/least; sum(<comparison>) -> sum of 1/0/NULL (SQLite compares to an integer, Postgres to a boolean)
  * identifiers are quoted like the schema's (gen_pg_schema.translate_sql), IS / IS NOT become IS [NOT] DISTINCT FROM
  * every statement ends with an explicit ORDER BY (the file's own); text sorts by the DATABASE collation, which equals SQLite's binary order only on a C / POSIX / C.UTF-8 database (Q-198c)
Usage:  python3 tools/gen_pg_analytics.py            # write db/analytics.pg.sql
        python3 tools/gen_pg_analytics.py --check    # exit 1 if the committed file is not what the generator produces
Library: pg_statements() -> {name: (title, sql)}   (used by tests/reference/test_analytics_parity.py)
"""
import os, re, sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import gen_pg_schema as g   # noqa: E402

ROOT = os.path.join(HERE, "..")
ANALYTICS = os.path.join(ROOT, "db", "analytics.sql")
OUT = os.path.join(ROOT, "db", "analytics.pg.sql")

KEY_PARTS = [("workspace", "workspace", "rel.ws_name"), ("team", "team", "rel.team"), ("type", "release_type", "rel.rtype"), ("version", "version", "rel.version"), ("segment", "segment", "rel.segment")]
KEY_COLUMNS = ["workspace", "team", "release_type", "version", "segment", "quarter"]


# ------------------------------------------------------------------------------------------------------------------ expansion
def quarter(x):
    """The quarter label of a date expression, in Postgres form (the SQLite form adds a comparison to an integer)."""
    yr = f"CAST(strftime('%Y', {x}) AS INTEGER)"
    mo = f"CAST(strftime('%m', {x}) AS INTEGER)"
    return (f"(CASE WHEN :fy = 1 THEN strftime('%Y', {x}) ELSE 'FY' || ({yr} + (CASE WHEN {mo} >= :fy THEN 1 ELSE 0 END)) END "
            f"|| '-Q' || ((({mo} - :fy + 12) % 12) / 3 + 1))")


def parse_and_expand(sql):
    blocks = re.split(r"\n-- (M\d+ .*)\n-- name: (\w+)\n", sql)
    fragments = {m.group(1): m.group(2) for m in re.finditer(r"-- @fragment (\w+)\n(.*?)\n-- @end", blocks[0], re.S)}

    def expand(q):
        q = re.sub(r"\{\{keys:(.*?)\}\}", lambda m: ",\n       ".join(
            [f"CASE WHEN instr(:by, ',{d},') > 0 THEN {c} ELSE '' END AS {a}" for d, a, c in KEY_PARTS]
            + [f"CASE WHEN instr(:by, ',quarter,') > 0 THEN {quarter(m.group(1))} ELSE '' END AS quarter"]), q, flags=re.S)
        q = re.sub(r"\{\{quarter:(.*?)\}\}", lambda m: quarter(m.group(1)), q, flags=re.S)
        q = q.replace("{{keycols}}", ", ".join(KEY_COLUMNS))
        return re.sub(r"\{\{(\w+)\}\}", lambda m: fragments[m.group(1)], q)

    return [(blocks[i], blocks[i + 1], expand(blocks[i + 2].strip().rstrip(";").strip())) for i in range(1, len(blocks), 3)]


# ----------------------------------------------------------------------------------------------------------------- translation
def T(text):
    return g.tokenize(text)


def W(text):
    return ("word", text)


def P(text):
    return ("punct", text)


def S(text):
    return ("str", text)


def _inner_text(tokens):
    return g.untok(tokens)


def _has_top_level_comparison(tokens):
    depth, case = 0, 0
    for k, t in enumerate(tokens):
        if t == P("("):
            depth += 1
        elif t == P(")"):
            depth -= 1
        elif t[0] == "word" and t[1].upper() == "CASE":
            case += 1
        elif t[0] == "word" and t[1].upper() == "END":
            case -= 1
        elif depth == 0 and case == 0:
            if t[0] == "punct" and t[1] in "<>=":
                return True
            if t[0] == "word" and t[1].upper() in ("IS", "LIKE", "BETWEEN", "IN", "EXISTS"):
                return True
    return False


def _timestamp(expr_tokens):
    return [W("CAST"), P("(")] + expr_tokens + [W(" AS timestamp"), P(")")]


def safe_division(tokens):
    """SQLite answers NULL for x / 0; Postgres raises 'division by zero' (an empty period divides a sum by a count of 0): the divisor becomes NULLIF(divisor, 0). A non-zero literal divisor is left alone."""
    out, i = [], 0
    while i < len(tokens):
        t = tokens[i]
        if t == P("/"):
            end = g._operand_right(tokens, i)
            start = g.next_sig(tokens, i)
            if end is not None:
                operand = tokens[start:end + 1]
                if not (len(operand) == 1 and operand[0][0] == "num" and float(operand[0][1]) != 0):
                    out.append(t)
                    out.extend(tokens[i + 1:start])
                    out.append(W("NULLIF("))
                    out.extend(safe_division(operand))
                    out.append(W(", 0)"))
                    i = end + 1
                    continue
        out.append(t)
        i += 1
    return out


def rewrite(tokens):
    """One pass over a token list: the SQLite functions Postgres does not have, innermost first."""
    out, i = [], 0
    while i < len(tokens):
        t = tokens[i]
        if t[0] == "word" and i + 1 < len(tokens) and tokens[i + 1] == P("("):
            close = g.match_paren(tokens, i + 1)
            inner = tokens[i + 2:close]
            args = [rewrite(a) for a in g.split_top(inner)]
            name = t[1].lower()
            one = args[0] if args else []
            if name == "julianday" and len(args) == 1:
                ms = [W("CAST(EXTRACT(EPOCH FROM ")] + _timestamp(one) + [W(") * 1000 AS bigint)")]
                out += [W("(CAST(")] + ms + [W(" + 210866760000000 AS double precision) / CAST(86400000 AS double precision))")]
            elif name == "date" and len(args) == 1:
                out += [W("substr(CAST(")] + one + [W(" AS text), 1, 10)")]
            elif name == "date" and len(args) == 2:
                mod = _inner_text(args[1]).strip()
                m = re.fullmatch(r"'([+-])(\d+) days?'", mod)
                if not m:
                    raise ValueError(f"date() modifier not translated: {mod}")
                out += [W("to_char(CAST(")] + one + [W(f" AS date) {m.group(1)} {m.group(2)}, 'YYYY-MM-DD')")]
            elif name == "strftime" and len(args) == 2:
                fmt = _inner_text(args[0]).strip()
                pg = {"'%Y'": "'YYYY'", "'%m'": "'MM'", "'%Y-%m'": "'YYYY-MM'"}[fmt]
                out += [W("to_char(")] + _timestamp(args[1]) + [W(f", {pg})")]
            elif name == "instr" and len(args) == 2:
                out += [W("strpos(")] + args[0] + [P(",")] + args[1] + [P(")")]
            elif name == "json_extract" and len(args) == 2:
                key = _inner_text(args[1]).strip()
                m = re.fullmatch(r"'\$\.(\w+)'", key)
                if not m:
                    raise ValueError(f"json_extract path not translated: {key}")
                out += [W("(CAST(")] + one + [W(f" AS json) ->> '{m.group(1)}')")]
            elif name == "json_each" and len(args) == 1:
                out += [W("app_json_each(")] + one + [P(")")]
            elif name == "round" and len(args) == 2:
                out += [W("CAST(round(CAST(")] + one + [W(" AS numeric), ")] + args[1] + [W(") AS double precision)")]
            elif name in ("max", "min") and len(args) == 2:
                out += [W("greatest(" if name == "max" else "least(")] + args[0] + [P(",")] + args[1] + [P(")")]
            elif name == "sum" and len(args) == 1 and _has_top_level_comparison(one):
                out += [W("sum(CASE WHEN (")] + one + [W(") THEN 1 WHEN NOT (")] + one + [W(") THEN 0 END)")]
            elif name == "cast" and len(inner) and re.search(r"\bAS\s+INTEGER\s*$", g.untok(inner), re.I):
                body = g.untok(inner)
                body = re.sub(r"\s+AS\s+INTEGER\s*$", "", body, flags=re.I)
                body_tokens = rewrite(T(body))
                text = g.untok(body_tokens)
                if re.search(r"\d\.\d|double precision", text) or "EXTRACT(EPOCH" in text:
                    out += [W("CAST(trunc(CAST(")] + body_tokens + [W(" AS double precision)) AS bigint)")]
                else:
                    out += [W("CAST(")] + body_tokens + [W(" AS bigint)")]
            else:
                out += [t, P("(")]
                for n, a in enumerate(args):
                    if n:
                        out.append(P(","))
                    out += a
                out.append(P(")"))
            i = close + 1
            continue
        out.append(t)
        i += 1
    return out


def params(sql):
    """:name -> @name outside string literals (the tokenizer splits ':' from the word, so look at the neighbours)."""
    tokens, out = g.tokenize(sql), []
    for k, (kind, text) in enumerate(tokens):
        is_param = kind == "punct" and text == ":" and k + 1 < len(tokens) and tokens[k + 1][0] == "word" and not (k and tokens[k - 1] == ("punct", ":"))
        out.append("@" if is_param else text)
    return "".join(out)


def quote_aliases(text):
    """Postgres folds an unquoted alias to lower case; SQLite keeps it, and the result's column names are part of the contract (AS TrainId, AS Owner)."""
    tokens = g.tokenize(text)
    aliases = set()
    for k, (kind, w) in enumerate(tokens):
        if kind == "word" and w != w.lower() and w != w.upper():
            j = g.prev_sig(tokens, k)
            if j >= 0 and tokens[j][0] == "word" and tokens[j][1].upper() == "AS" and not (k and tokens[k - 1] == ("punct", '"')):
                aliases.add(w)
    out = []
    for k, (kind, w) in enumerate(tokens):
        if kind == "word" and w in aliases and not (k and tokens[k - 1] == ("punct", '"')) and not (k and tokens[k - 1] == ("punct", ".")):
            out.append(f'"{w}"')
        else:
            out.append(w)
    return "".join(out)


TEXT_KEYS = {"quarter", "workspace", "team", "release_type", "version", "segment", "track", "reason", "title", "value", "due_on", "gate_id",
             "GateName", "Name", "Title", "StepCode", "SourceSystem", "Id", "DueOn", "StartsAt", "ActualEndAt", "RequestedAt", "SequenceOrder_text"}


def binary_order(text):
    """SQLite sorts text by bytes; Postgres by the database's collation (en_US ignores punctuation, so '(no team)' sorts after 'Channels').
    Every ORDER BY item that is a text column, or lower(...) of one, gets COLLATE "C": the figures then come in the same order on any Postgres."""
    tokens = g.tokenize(text)
    out, i = [], 0
    while i < len(tokens):
        t = tokens[i]
        if t[0] == "word" and t[1].upper() == "ORDER":
            j = g.next_sig(tokens, i)
            if j < len(tokens) and tokens[j][0] == "word" and tokens[j][1].upper() == "BY":
                k, depth = j + 1, 0
                while k < len(tokens):
                    tk = tokens[k]
                    if tk == P("("):
                        depth += 1
                    elif tk == P(")"):
                        if depth == 0:
                            break
                        depth -= 1
                    elif depth == 0 and (tk == P(";") or (tk[0] == "word" and tk[1].upper() in ("LIMIT", "UNION"))):
                        break
                    k += 1
                items = g.split_top(tokens[j + 1:k])
                out.extend(tokens[i:j + 1])
                for n, item in enumerate(items):
                    if n:
                        out.append(P(","))
                    sig = [x for x in item if g.is_sig(x)]
                    tail = []
                    while sig and sig[-1][0] == "word" and sig[-1][1].upper() in ("ASC", "DESC"):
                        tail.insert(0, sig.pop())
                    body = "".join(x[1] for x in sig)
                    last = re.split(r"[.]", re.sub(r'"', "", re.sub(r"\s+", "", body)))[-1]
                    simple = re.fullmatch(r'(?:"?\w+"?\.)?"?\w+"?', body) is not None and last in TEXT_KEYS
                    lowered = body.lower().startswith("lower(")
                    if simple or lowered:
                        lead = [x for x in item if not g.is_sig(x)]
                        out.extend(lead[:1] if lead else [])
                        out.extend(sig)
                        out.append(W(' COLLATE "C"'))
                        for tt in tail:
                            out.append(W(" " + tt[1]))
                        if item and item[-1][0] == "ws":
                            out.append(item[-1])
                    else:
                        out.extend(item)
                i = k
                continue
        out.append(t)
        i += 1
    return g.untok(out)


def translate(sql, idents):
    tokens = rewrite(safe_division(g.tokenize(sql)))
    text = g.untok(tokens)
    text = g.translate_sql(text, idents, where="analytics")
    return params(binary_order(quote_aliases(text)))


def _idents():
    toks = g.tokenize(open(g.SCHEMA, encoding="utf-8").read())
    return g.collect_idents(g.split_statements(toks))


def pg_statements():
    idents = _idents()
    out = {}
    for title, name, sql in parse_and_expand(open(ANALYTICS, encoding="utf-8").read()):
        out[name] = (title, translate(sql, idents))
    return out


def render():
    head = ("-- GENERATED by tools/gen_pg_analytics.py from db/analytics.sql (REOS-198). Do not edit: change db/analytics.sql, then run the tool.\n"
            "-- Postgres form of the 36 metrics. Parameters are @name (Npgsql); fragments are already expanded. tests/reference/test_analytics_parity.py proves every figure equals SQLite's.\n")
    parts = [head]
    for name, (title, sql) in pg_statements().items():
        parts.append(f"\n-- {title}\n-- name: {name}\n{sql};\n")
    return "".join(parts)


def main(argv):
    text = render()
    if "--check" in argv:
        have = open(OUT, encoding="utf-8").read() if os.path.exists(OUT) else ""
        if have != text:
            print("db/analytics.pg.sql is stale: run python3 tools/gen_pg_analytics.py", file=sys.stderr)
            return 1
        print("db/analytics.pg.sql is current")
        return 0
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    print(f"wrote {OUT}: {len(text.splitlines())} lines")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

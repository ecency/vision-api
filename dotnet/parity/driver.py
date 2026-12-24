#!/usr/bin/env python3
"""Differential parity driver: fire an identical request catalog at the Node
reference and the C# candidate, then diff responses + recorded upstream traffic.

Usage:
  driver.py catalog                 -> print the generated catalog
  driver.py run <name> <base_url>   -> run catalog against a target, save results
  driver.py diff <run_a> <run_b>    -> compare two result files (auto-loose on
                                       cases where two same-target runs differ)
"""
import os
import json
import re
import sys
import time
import urllib.parse
import urllib.request
import urllib.error
from pathlib import Path

HERE = Path(__file__).parent
# The route table drives the catalog. Defaults to the C# Routes.cs one level
# up; override with VAPI_ROUTES_CS (or point VAPI_INDEX_TSX at a legacy
# Express index.tsx to test an old Node build).
ROUTES_CS = Path(os.environ.get(
    "VAPI_ROUTES_CS", HERE.parent / "EcencyApi" / "Handlers" / "Routes.cs"))
INDEX_TSX = os.environ.get("VAPI_INDEX_TSX")
MOCK = os.environ.get("VAPI_MOCK_URL", "http://127.0.0.1:15999")

# ---------------------------------------------------------------- catalog ---

PARAM_VALUES = {
    "username": "good-karma",
    "chain": "eth",
    "address": "0x1111111111111111111111111111111111111111",
    "duration": "week",
    "fiat": "usd",
    "token": "hive",
    "year": "2026",
    "account": "good-karma",
    "community": "hive-139531",
}

# Route-specific populated bodies (minimal variant is always {}).
BODIES = {
    "/search-api/search": {"q": "ecency", "sort": "newest", "hide_low": "0",
                           "votes": 0, "include_nsfw": 0, "since": ""},
    "/search-api/search-follower": {"q": "e", "following": "good-karma"},
    "/search-api/search-following": {"q": "e", "follower": "good-karma"},
    "/search-api/search-account": {"q": "ecency", "limit": 5, "random": 0},
    "/search-api/search-tag": {"q": "hive", "limit": 0, "random": 1},
    "/search-api/search-path": {"q": "@good-karma/about"},
    "/search-api/similar": {"author": "good-karma", "permlink": "about",
                            "tags": [], "since": None},
    "/auth-api/hs-token-refresh": {"code": "bm90LWEtdG9rZW4"},
    "/auth-api/hs-token-create": {"username": "alice",
                                  "password": "P5JRFhxvW9zZ1QqWzSp6ZoPhq6yGKPrM",
                                  "app": "ecency.app"},
    "/private-api/comment-history": {"author": "good-karma", "permlink": "about",
                                     "onlyMeta": ""},
    "/private-api/points": {"username": "good-karma"},
    "/private-api/point-list": {"username": "good-karma", "type": 0},
    "/private-api/account-create": {"username": "newuser123", "email": "x@example.com",
                                    "referral": "", "captchaToken": "tok"},
    "/private-api/account-create-friend": {"username": "newuser123",
                                           "email": "x@example.com", "friend": True},
    "/private-api/subscribe": {"email": "x@example.com"},
    "/private-api/favorite-tags-check": {"code": "invalid", "tag": "photography"},
    "/private-api/favorite-tags-add": {"code": "invalid", "tag": "photography"},
    "/private-api/favorite-tags-delete": {"code": "invalid", "tag": "photography"},
    "/private-api/notifications": {"code": "invalid", "filter": "", "since": 0,
                                   "limit": 50, "user": "good-karma"},
    "/private-api/report": {"type": "content", "data": {"a": 1}},
    "/private-api/request-delete": {"code": "invalid"},
    "/private-api/post-reblogs": {"author": "good-karma", "permlink": "about"},
    "/private-api/post-reblog-count": {"author": "good-karma", "permlink": "about"},
    "/private-api/post-tips": {"author": "good-karma", "permlink": "about"},
    "/private-api/wallets-add": {"code": "invalid", "username": "x",
                                 "token": "BTC", "address": "bc1qxyz", "meta": {}},
    "/private-api/wallets-chkuser": {"username": "good-karma"},
    "/private-api/engine-api": {"jsonrpc": "2.0", "method": "find",
                                "params": {"contract": "tokens", "table": "balances",
                                           "query": {"account": "good-karma"}}, "id": 1},
    "/private-api/stripe-create-intent": {"code": "invalid", "amount": 4.99,
                                          "currency": "usd", "gift_recipient": " Bob ",
                                          "gift_message": "hi"},
    "/private-api/stripe-order-status": {"code": "invalid", "order_id": "ord_1"},
    "/private-api/streak-freeze/buy": {"code": "invalid", "idempotency_key": "  "},
    "/wallet-api/portfolio": {"username": "good-karma", "currency": "usd"},
    "/wallet-api/portfolio-v2": {"username": "good-karma", "currency": "usd"},
    "/private-api/rpc/eth": {"jsonrpc": "2.0", "method": "eth_getBalance",
                             "params": ["0x1111111111111111111111111111111111111111", "latest"],
                             "id": 1},
}

QUERIES = {
    "/private-api/leaderboard/week": "?dummy=1",
    "/private-api/waves/feed": "?host=ecency.waves&limit=20&page=2",
    "/private-api/waves/shorts": "?host=leothreads&limit=0",
    "/private-api/waves/tags": "?host=ecency.waves",
    "/private-api/waves/account": "?host=ecency.waves&username=good-karma",
    "/private-api/waves/following": "?host=ecency.waves&username=good-karma",
    "/private-api/waves/trending/tags": "?host=ecency.waves&hours=24",
    "/private-api/waves/trending/authors": "?host=ecency.waves",
    "/private-api/promoted-entries": "?limit=10&short_content=1",
    "/private-api/engine-chart-api": "?symbol=LEO&interval=daily",
    "/private-api/engine-account-history": "?account=good-karma&symbol=LEO&limit=20",
    "/private-api/market-data/usd/hive": "",
    "/private-api/pub-notifications/good-karma": "",
}

AUTH_CODE_PROBE = {"code": "eyJub3QiOiJ2YWxpZCJ9"}  # decodes to {"not":"valid"} -> structure fail


def load_routes():
    """Parse the route table: C# Routes.cs (default) or a legacy index.tsx."""
    routes = []
    if INDEX_TSX:
        src = Path(INDEX_TSX).read_text()
        for m in re.finditer(r'\.(get|post)\("(\^?[^"]+?)\$?",', src):
            method, path = m.group(1).upper(), m.group(2).lstrip("^")
            if path in ("*",):
                continue
            concrete = re.sub(r":(\w+)(\([^)]*\))?",
                              lambda p: PARAM_VALUES.get(p.group(1), "x"), path)
            routes.append({"method": method, "path": concrete, "template": path})
        return routes
    src = ROUTES_CS.read_text()
    for m in re.finditer(r'app\.Map(Get|Post)\("([^"]+)"', src):
        method, path = m.group(1).upper(), m.group(2)
        # {param} / {param:regex(...)} -> concrete sample values
        concrete = re.sub(r"\{(\w+)[^}]*\}",
                          lambda p: PARAM_VALUES.get(p.group(1), "x"), path)
        routes.append({"method": method, "path": concrete, "template": path})
    return routes


def build_catalog():
    cases = []
    seen = set()
    for r in load_routes():
        key = (r["method"], r["path"])
        if key in seen:
            continue
        seen.add(key)
        base = r["path"] + QUERIES.get(r["path"], "")
        if r["method"] == "POST":
            cases.append({"id": f"{r['path']}::min", "method": "POST", "url": base, "body": {}})
            body = BODIES.get(r["path"], {"code": "invalid-code", "probe": True})
            cases.append({"id": f"{r['path']}::pop", "method": "POST", "url": base, "body": body})
            if "code" in json.dumps(body):
                cases.append({"id": f"{r['path']}::badcode", "method": "POST", "url": base,
                              "body": {**body, **AUTH_CODE_PROBE}})
        else:
            cases.append({"id": f"{r['path']}::get", "method": "GET", "url": base, "body": None})
    # error-shape probes through the generic proxy path (upstream status/body forwarding)
    cases.append({"id": "fallback::root", "method": "GET", "url": "/", "body": None})
    cases.append({"id": "fallback::deep", "method": "GET", "url": "/no/such/route", "body": None})
    cases.append({"id": "health::get", "method": "GET", "url": "/healthcheck.json", "body": None})
    cases.append({"id": "badjson::post", "method": "POST", "url": "/private-api/points",
                  "body": None, "raw_body": '{"broken": '})
    return cases


# -------------------------------------------------------------------- run ---

def mark(case_id, client):
    try:
        urllib.request.urlopen(f"{MOCK}/__marker__?id={urllib.parse.quote(case_id)}&client={client}", timeout=5)
    except Exception:
        pass


def run(name, base):
    results = {}
    cases = build_catalog()
    for c in cases:
        mark(c["id"], name)
        url = base + c["url"]
        data = None
        headers = {}
        if c["method"] == "POST":
            raw = c.get("raw_body")
            data = raw.encode() if raw is not None else json.dumps(c["body"]).encode()
            headers["Content-Type"] = "application/json"
        t0 = time.time()
        status, ctype, body = -1, "", ""
        # Retry transport-level failures (connection refused / reset under rapid
        # sequential load) — these are harness noise, not a parity signal. HTTP
        # error statuses are real responses and are NOT retried.
        for attempt in range(4):
            req = urllib.request.Request(url, data=data, method=c["method"], headers=headers)
            try:
                with urllib.request.urlopen(req, timeout=30) as resp:
                    body = resp.read().decode("utf-8", "replace")
                    status, ctype = resp.status, resp.headers.get("Content-Type", "")
                break
            except urllib.error.HTTPError as e:
                body = e.read().decode("utf-8", "replace")
                status, ctype = e.code, e.headers.get("Content-Type", "")
                break
            except Exception as e:
                body, status, ctype = f"__transport_error__: {e}", -1, ""
                time.sleep(0.25 * (attempt + 1))
        results[c["id"]] = {
            "status": status,
            "contentType": ctype.split(";")[0].strip(),
            "body": body,
            "ms": round((time.time() - t0) * 1000),
        }
    out = HERE / f"run-{name}.json"
    out.write_text(json.dumps(results, indent=1, sort_keys=True))
    print(f"{name}: {len(results)} cases -> {out}")


# ------------------------------------------------------------------- diff ---

def norm_body(text):
    try:
        return json.loads(text)
    except ValueError:
        return text


AI_TRANSCRIBE_DIVERGENCE = (
    "Dictation route added after the port (ePoints ai-transcribe). The reference build "
    "has no such route and answers 404; this one validates the request and answers "
    "400/401. Deterministic and additive -- no behavior the reference ever had is "
    "changing, so there is nothing meaningful to diff. The catalog generates ::min, "
    "::pop and ::badcode for every POST route, which is why all three appear here."
)

LISTEN_DIVERGENCE = (
    "Listen routes added after the port (ePoints listen-status / listen: post audio "
    "unlocked with Points). The reference build has no such route and answers 404; this "
    "one validates the request and answers 400/401 or proxies. Deterministic and "
    "additive -- no behavior the reference ever had is changing."
)

FAVORITE_TAGS_DIVERGENCE = (
    "Followed-hashtag routes added after the port (the favorites passthroughs, keyed by "
    "tag instead of account). The reference build has no such route and answers 404; "
    "this one validates the signed code and answers 401 or proxies. Deterministic and "
    "additive -- no behavior the reference ever had is changing."
)

AI_IMAGES_DIVERGENCE = (
    "Per-user AI image history route added after the port (ePoints users/<u>/ai-images). "
    "The reference build has no such route and answers 404; this one validates the "
    "signed code and answers 401 or proxies the history. Deterministic and additive -- "
    "no behavior the reference ever had is changing."
)

WALLETS_ADD_DIVERGENCE = (
    "The reference build forwards every wallets-add body. This one answers 406 with the "
    "service's own body for a name that is not an account name, as in all three catalog "
    "bodies, and 401 for an existing account without its login. A sign-up is forwarded "
    "as before. Covered by WalletsAddLoginTests and WalletsAddForwardTests."
)

CURATION_DESK_DIVERGENCE = (
    "Curation desk gateway route added after the port. The reference build has no such "
    "route and answers 404 (POST) or the unmatched-GET template page; this one answers "
    "503 while its shared secret is unconfigured (before it validates anything), 401 "
    "for a missing or invalid signed code, 400 for a rejected path or body, and "
    "otherwise proxies. Deterministic and "
    "additive -- no behavior the reference ever had is changing."
)

CURATION_DESK_ROUTES = [
    "/private-api/curation-desk/feed::get",
    "/private-api/curation-desk/status::get",
    "/private-api/curation-desk/roster::get",
    "/private-api/curation-desk/recommendations::get",
    "/private-api/curation-desk/post/x/x::get",
    "/private-api/curation-desk/recommender/good-karma::get",
] + [
    f"/private-api/curation-desk/{route}::{case}"
    for route in ("roster-feed", "tick", "mark", "mark-clear", "marks", "cursor",
                  "recommend-meta", "recommendation-dismiss", "ingest",
                  # Guest curator applications, added with the desk's apply page.
                  "application-apply", "application-mine", "application-withdraw",
                  "application-list", "application-decide", "application-window",
                  # Electing them: the roster votes, a quorum grants the seat.
                  "application-vote")
    for case in ("min", "pop", "badcode")
]

RECOVERY_DIVERGENCE = (
    "Self-serve account recovery routes added after the port. The reference build has "
    "no such route and answers 404 (POST) or the unmatched-GET template page; this one "
    "validates the request (400), checks the captcha and the chain, and otherwise "
    "proxies. Deterministic and additive -- no behavior the reference ever had is "
    "changing."
)

RECOVERY_ROUTES = ["/private-api/recovery/status::get"] + [
    f"/private-api/recovery/{route}::{case}"
    for route in ("start", "prove", "verify-code", "complete")
    for case in ("min", "pop", "badcode")
]

# Cases where the C# port intentionally differs from Node (Node bugs the port fixes).
RECAP_DIVERGENCE = (
    "Year recap routes, added after the port. The reference build has no such route, so it "
    "answers with the unmatched-GET template page while this one proxies the recap snapshot. "
    "Purely additive.")

RECAP_OWNER_DIVERGENCE = (
    "Owner year recap routes, added after the port. The reference build has no such route "
    "and answers 404 (POST); this one answers 503 while the shared service secret is "
    "unconfigured (before it validates anything), 401 for a missing or invalid signed code, "
    "400 for a bad year or flag, and otherwise proxies. Purely additive.")

RECAP_OWNER_ROUTES = [
    f"/private-api/recap/{route}::{case}"
    for route in ("owner", "visibility")
    for case in ("min", "pop", "badcode")
]

KNOWN_DIVERGENCES = {
    "/private-api/recap/2026/good-karma::get": RECAP_DIVERGENCE,
    "/private-api/recap/2026/community/hive-139531::get": RECAP_DIVERGENCE,
    **{route: RECAP_OWNER_DIVERGENCE for route in RECAP_OWNER_ROUTES},
    "/auth-api/hs-token-refresh::min":
        "Node hangs the socket (unhandled promise rejection: code.replace on undefined) "
        "when `code` is missing; the C# port returns 401 Unauthorized instead.",
    "/private-api/request-delete::min":
        "Old route table sent request-delete to the report handler (400 for the mobile "
        "payload); it now returns the account-deletion acknowledgment stub (200).",
    "/private-api/request-delete::pop":
        "Same request-delete rerouting as ::min.",
    "/private-api/request-delete::badcode":
        "Same request-delete rerouting as ::min.",
    "/private-api/wallets-add::min": WALLETS_ADD_DIVERGENCE,
    "/private-api/wallets-add::pop": WALLETS_ADD_DIVERGENCE,
    "/private-api/wallets-add::badcode": WALLETS_ADD_DIVERGENCE,
    "/private-api/post-tips/x/x::get":
        "New cacheable GET twin of POST /private-api/post-tips. The reference build "
        "has no such route, so it answers with the unmatched-GET template page while "
        "this one proxies the tips payload. Deterministic and additive; the POST case "
        "still covers the shared upstream behavior.",
    # Dictation routes, added after the port. The reference build predates them and so
    # answers 404, while this build validates and answers 400/401. Purely additive: no
    # behavior the reference ever had is changing, so there is nothing to compare.
    "/private-api/ai-transcribe-price::min":
        AI_TRANSCRIBE_DIVERGENCE,
    "/private-api/ai-transcribe-price::pop":
        AI_TRANSCRIBE_DIVERGENCE,
    "/private-api/ai-transcribe-price::badcode":
        AI_TRANSCRIBE_DIVERGENCE,
    "/private-api/ai-transcribe::min":
        AI_TRANSCRIBE_DIVERGENCE,
    "/private-api/ai-transcribe::pop":
        AI_TRANSCRIBE_DIVERGENCE,
    "/private-api/ai-transcribe::badcode":
        AI_TRANSCRIBE_DIVERGENCE,
    # Per-user AI image history, added after the port (ePoints users/<u>/ai-images).
    # Same shape as the dictation entries: the reference build has no such route and
    # answers 404 while this one validates the code and answers 401/proxies. Additive.
    "/private-api/ai-images::min":
        AI_IMAGES_DIVERGENCE,
    "/private-api/ai-images::pop":
        AI_IMAGES_DIVERGENCE,
    "/private-api/ai-images::badcode":
        AI_IMAGES_DIVERGENCE,
    # Listen routes, added after the port. Additive, same shape as the entries above.
    "/private-api/listen-status::min":
        LISTEN_DIVERGENCE,
    "/private-api/listen-status::pop":
        LISTEN_DIVERGENCE,
    "/private-api/listen-status::badcode":
        LISTEN_DIVERGENCE,
    "/private-api/listen::min":
        LISTEN_DIVERGENCE,
    "/private-api/listen::pop":
        LISTEN_DIVERGENCE,
    "/private-api/listen::badcode":
        LISTEN_DIVERGENCE,
    # Followed-hashtag passthroughs, added after the port. Same shape as the entries
    # above: additive routes the reference build never had.
    "/private-api/favorite-tags::min":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags::pop":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags::badcode":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-check::min":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-check::pop":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-check::badcode":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-add::min":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-add::pop":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-add::badcode":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-delete::min":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-delete::pop":
        FAVORITE_TAGS_DIVERGENCE,
    "/private-api/favorite-tags-delete::badcode":
        FAVORITE_TAGS_DIVERGENCE,
    # Curation desk routes, added after the port: six public reads and eight signed
    # writes. Same shape as the entries above; one entry per generated case.
    **{case: CURATION_DESK_DIVERGENCE for case in CURATION_DESK_ROUTES},
    # Self-serve account recovery routes, added after the port. Same shape as above.
    **{case: RECOVERY_DIVERGENCE for case in RECOVERY_ROUTES},
}

# Deliberately NOT listed above: /wallet-api/portfolio-v2::pop, whose HP action list
# gained set_withdraw_vesting_route (the reference build emits only
# delegate_vesting_shares and withdraw_vesting). A KNOWN_DIVERGENCES entry skips the
# case entirely — status and content-type included — which would blind this large
# aggregation endpoint to unrelated regressions. Its body is already exempt for a
# better reason: balances and APR move every block, so the run-vs-run comparison puts
# it in `loose`, which still checks status and content-type. Add an entry here only
# for a divergence that is deterministic and not already loose.
#
# Also not listed: /private-api/ai-assist::{min,pop,badcode}. Those catalog bodies
# carry an empty or invalid `code`, so both this build and the reference image
# answer 401 before any upstream call and the responses still match. A keyed retry
# is different only after a valid code: this build copies `idempotency_key` onto
# the upstream body when the client sent one (so a repeat recovers the same paid
# assist instead of being charged again) and omits it when the client did not. The
# reference image dropped the field either way. The catalog never sends a valid
# code, so that difference is covered by AiAssistHandlerTests rather than an entry
# here — an entry would skip status, content-type, and body and hide unrelated
# regressions on the route.
#
# Also not listed: the 503 "Service Unavailable" (with Retry-After) that every
# route validating a session code answers when the account keys could not be read
# (node error, timeout, unusable answer); the reference build answered 401. It
# happens only when the chain is read and the read fails, and no catalog case
# reaches that read (every catalog code is malformed and refused before it), so
# every case still matches and an entry would only skip whole routes.
# Covered by TokenCheckUnavailableTests instead.


# How the template page and the 404 page of Routes.Fallback begin.
PAGES = (
    '<!DOCTYPE html>\n            <html lang="en">\n',
    '<!DOCTYPE html>\n<html lang="en">\n<head>\n<meta charset="utf-8">\n<title>Error</title>\n</head>\n<body>\n<pre>Cannot ',
)


def reference_type(r):
    """The reference sends texts as text/html, this build as text/plain. The two pages are HTML in both."""
    is_text = r["contentType"] == "text/html" and not r["body"].startswith(PAGES)
    return "text/plain" if is_text else r["contentType"]


def diff(a_name, b_name, loose_name=None):
    a = json.loads((HERE / f"run-{a_name}.json").read_text())
    b = json.loads((HERE / f"run-{b_name}.json").read_text())
    loose = set()
    if loose_name:
        l = json.loads((HERE / f"run-{loose_name}.json").read_text())
        for k in a:
            if k in l and (a[k]["status"], norm_body(a[k]["body"])) != (l[k]["status"], norm_body(l[k]["body"])):
                loose.add(k)
    mismatches = []
    known = []
    for k in sorted(set(a) | set(b)):
        if k in KNOWN_DIVERGENCES:
            known.append({"case": k, "reason": KNOWN_DIVERGENCES[k]})
            continue
        ra, rb = a.get(k), b.get(k)
        if ra is None or rb is None:
            mismatches.append({"case": k, "kind": "missing", "a": bool(ra), "b": bool(rb)})
            continue
        if k in loose:
            if ra["status"] != rb["status"] or reference_type(ra) != rb["contentType"]:
                mismatches.append({"case": k, "kind": "loose-status",
                                   "a": [ra["status"], ra["contentType"]],
                                   "b": [rb["status"], rb["contentType"]]})
            continue
        if ra["status"] != rb["status"]:
            mismatches.append({"case": k, "kind": "status", "a": ra["status"], "b": rb["status"],
                               "abody": ra["body"][:200], "bbody": rb["body"][:200]})
            continue
        if reference_type(ra) != rb["contentType"]:
            mismatches.append({"case": k, "kind": "content-type",
                               "a": ra["contentType"], "b": rb["contentType"]})
            continue
        if norm_body(ra["body"]) != norm_body(rb["body"]):
            mismatches.append({"case": k, "kind": "body",
                               "a": ra["body"][:300], "b": rb["body"][:300]})
    print(json.dumps({"cases": len(set(a) | set(b)), "loose": sorted(loose),
                      "knownDivergences": known, "mismatches": mismatches}, indent=1))
    return 1 if mismatches else 0


if __name__ == "__main__":
    cmd = sys.argv[1]
    if cmd == "catalog":
        print(json.dumps(build_catalog(), indent=1))
    elif cmd == "run":
        run(sys.argv[2], sys.argv[3])
    elif cmd == "diff":
        sys.exit(diff(sys.argv[2], sys.argv[3], sys.argv[4] if len(sys.argv) > 4 else None))

#!/bin/bash
# Provisions TxnWatch's HEC token over splunkd's REST API. Runs once per `docker compose --profile splunk up`,
# after Splunk is healthy, and is idempotent (the kafka-init pattern).
#
# Why not the image's SPLUNK_HEC_TOKEN: splunk-ansible creates that token without `index`/`indexes`, so it can
# write to any index. TxnWatch's token may write to the txnwatch index and nothing else (least privilege).
#
# TLS is verified: --cacert with the dev CA, never -k. The admin password and the token reach curl on stdin
# (-K -), not on its command line, so neither shows up in `ps`. The token is never printed.
set -euo pipefail

SPLUNK_URL="${SPLUNK_URL:-https://splunk:8089}"
CA_FILE="${CA_FILE:-/certs/txnwatch-dev-ca.pem}"
TOKEN_NAME="txnwatch"
INDEX="txnwatch"
HEC_APP="splunk_httpinput"   # where Splunk keeps HEC tokens (Settings > Data inputs > HTTP Event Collector)

: "${SPLUNK_PASSWORD:?SPLUNK_PASSWORD is empty: set your own in .env (README, Start it)}"
: "${SPLUNK_HEC_TOKEN:?SPLUNK_HEC_TOKEN is empty: set a new GUID in .env (README, Start it)}"
# Never the value in a message: only whether it has the right shape.
if ! [[ "$SPLUNK_HEC_TOKEN" =~ ^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$ ]]; then
  echo "ERROR: SPLUNK_HEC_TOKEN in .env is not a GUID: make one with [guid]::NewGuid() (README, Start it)." >&2
  exit 1
fi

# A value inside double quotes in a curl config file: escape backslashes and quotes.
quote() { local v="${1//\\/\\\\}"; printf '"%s"' "${v//\"/\\\"}"; }

credentials() { printf 'user = %s\n' "$(quote "admin:$SPLUNK_PASSWORD")"; }

# curl with its config (credentials, secret fields) on stdin. Prints the body on success; on HTTP >= 400 prints the
# status and Splunk's error message to stderr and fails. (The image's curl predates --fail-with-body.)
curl_config_stdin() {
  local method="$1" path="$2" body code
  shift 2
  body="$(mktemp)"
  if ! code="$(curl --silent --show-error --cacert "$CA_FILE" -K - -o "$body" -w '%{http_code}' \
      -X "$method" "$SPLUNK_URL$path" "$@")"; then
    rm -f "$body"
    return 1
  fi
  if [ "$code" -ge 400 ]; then
    echo "HTTP $code for $method ${path%%\?*}: $(head -c 400 "$body")" >&2
    rm -f "$body"
    return 1
  fi
  cat "$body"
  rm -f "$body"
}

# api METHOD PATH [curl args]
api() { credentials | curl_config_stdin "$@"; }

# The same, with secret form fields (name=value lines) passed in curl's config, not argv.
api_with_secret_fields() {
  local method="$1" path="$2" fields="$3"
  shift 3
  { credentials; printf '%s\n' "$fields"; } | curl_config_stdin "$method" "$path" "$@"
}

json() { python3 -c "$1"; }

echo "Splunk REST: $SPLUNK_URL (TLS verified against $(basename "$CA_FILE"))"

# 1. The index comes from the txnwatch app (docker/splunk/apps/txnwatch/default/indexes.conf). If it's missing,
#    the app didn't load, and a token limited to it would be useless.
if ! api GET "/services/data/indexes/$INDEX?output_mode=json" > /dev/null; then
  echo "ERROR: index '$INDEX' does not exist. Is the txnwatch app mounted at /opt/splunk/etc/apps/txnwatch?" >&2
  exit 1
fi
echo "Index '$INDEX' exists."

token_path="/servicesNS/nobody/$HEC_APP/data/inputs/http"
existing="$(api GET "$token_path/$TOKEN_NAME?output_mode=json" 2>/dev/null || true)"

# Prints "same" if the existing token already has the wanted value and settings, otherwise "different".
state="$(printf '%s' "$existing" | EXPECTED_TOKEN="$SPLUNK_HEC_TOKEN" INDEX="$INDEX" json '
import json, os, sys
raw = sys.stdin.read()
try:
    c = json.loads(raw)["entry"][0]["content"]
except Exception:
    print("missing"); sys.exit()
ok = (c.get("token") == os.environ["EXPECTED_TOKEN"]
      and c.get("index") == os.environ["INDEX"]
      and c.get("indexes") in ([os.environ["INDEX"]], os.environ["INDEX"])
      and str(c.get("useACK", "0")) in ("0", "false", "False")
      and str(c.get("disabled")) in ("0", "false", "False"))
print("same" if ok else "different")
')"

# 2. Create or replace the token.
case "$state" in
  same)
    echo "HEC token '$TOKEN_NAME' is already provisioned: unchanged."
    ;;
  different | missing)
    if [ "$state" = "different" ]; then
      echo "HEC token '$TOKEN_NAME' exists with other settings or another value: deleting and recreating it."
      api DELETE "$token_path/$TOKEN_NAME" > /dev/null
    fi
    api_with_secret_fields POST "$token_path" "data-urlencode = $(quote "token=$SPLUNK_HEC_TOKEN")" \
      --data-urlencode "name=$TOKEN_NAME" \
      --data-urlencode "index=$INDEX" \
      --data-urlencode "indexes=$INDEX" \
      --data-urlencode "useACK=0" \
      --data-urlencode "disabled=0" \
      --data-urlencode "description=TxnWatch apps (Serilog HEC sink). Provisioned by docker/splunk/splunk-init.sh." \
      > /dev/null
    echo "HEC token '$TOKEN_NAME' created."
    ;;
esac

# 3. Read it back and check it, the way create-topics.sh checks partition counts.
api GET "$token_path/$TOKEN_NAME?output_mode=json" | EXPECTED_TOKEN="$SPLUNK_HEC_TOKEN" INDEX="$INDEX" json '
import json, os, sys
c = json.load(sys.stdin)["entry"][0]["content"]
problems = []
if c.get("token") != os.environ["EXPECTED_TOKEN"]: problems.append("token value differs from SPLUNK_HEC_TOKEN")
if c.get("index") != os.environ["INDEX"]: problems.append("default index is %r" % c.get("index"))
indexes = c.get("indexes")
indexes = indexes if isinstance(indexes, list) else [indexes]
if indexes != [os.environ["INDEX"]]: problems.append("allowed indexes are %r" % indexes)
if str(c.get("disabled")) not in ("0", "false", "False"): problems.append("token is disabled")
if problems:
    sys.exit("ERROR: HEC token check failed: " + "; ".join(problems))
print("HEC token check: default index %s, allowed indexes %s, enabled, useACK %s." % (c["index"], indexes, c.get("useACK")))
'

# 4. Least privilege for the whole HEC: no other enabled token may exist (e.g. one created by hand in the UI,
#    or splunk-ansible's splunk_hec_token if SPLUNK_HEC_TOKEN were ever passed to the splunk container).
api GET "/servicesNS/nobody/-/data/inputs/http?output_mode=json&count=0" | TOKEN_NAME="$TOKEN_NAME" json '
import json, os, sys
others = [e["name"] for e in json.load(sys.stdin)["entry"]
          if str(e["content"].get("disabled")) in ("0", "false", "False")
          and e["name"] not in (os.environ["TOKEN_NAME"], "http://" + os.environ["TOKEN_NAME"])]
if others:
    sys.exit("ERROR: other enabled HEC tokens exist: %s. Disable or delete them." % ", ".join(others))
print("No other enabled HEC tokens.")
'

echo "Splunk is provisioned."

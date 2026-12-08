#!/bin/bash
# Creates TxnWatch's private development CA and one server certificate for the local Splunk.
# Runs as the one-shot splunk-certs container (same image as Splunk, so no second download) before Splunk starts.
# Idempotent: existing files are kept, so restarting the stack never changes the CA the apps trust.
#
#   certs/txnwatch-dev-ca.pem    the dev CA's certificate. Trusted ONLY by TxnWatch (Splunk:TrustedCaFile), never by
#                                Windows.
#   certs/splunk-server.pem      server certificate + its key + the CA, the layout Splunk wants for serverCert.
#                                SAN IP:127.0.0.1, DNS:localhost, DNS:splunk. Served on HEC (8088) and splunkd (8089).
#   ca-key/txnwatch-dev-ca.key   the dev CA's private key. In its own folder, which only this one-shot container
#                                mounts: Splunk and splunk-init mount certs/ and never see it, so code running inside
#                                Splunk can't mint certificates TxnWatch would trust.
#
# Simplification (dev only): the keys are unencrypted, and the CA publishes no revocation list.
# Delete docker/splunk/certs/ and docker/splunk/ca-key/ to start over; the next
# `docker compose --profile splunk up -d` makes new ones.
set -euo pipefail

# The first one-shot, so also the gate for .env's two Splunk values: the image only warns about an empty
# SPLUNK_PASSWORD and starts anyway, and .env.example leaves both empty. Checks shapes only; never prints a value.
password="${SPLUNK_PASSWORD:-}"
if [ "${#password}" -lt 8 ]; then
  echo "ERROR: SPLUNK_PASSWORD in .env is empty or shorter than 8 characters: set your own (README, Start it)." >&2
  exit 1
fi
unset password
if ! [[ "${SPLUNK_HEC_TOKEN:-}" =~ ^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$ ]]; then
  echo "ERROR: SPLUNK_HEC_TOKEN in .env is empty or not a GUID: make one with [guid]::NewGuid() (README, Start it)." >&2
  exit 1
fi

CERT_DIR="${CERT_DIR:-/certs}"
CA_KEY_DIR="${CA_KEY_DIR:-/ca-key}"
DAYS="${CERT_DAYS:-365}"
CA_KEY="$CA_KEY_DIR/txnwatch-dev-ca.key"
CA_PEM="$CERT_DIR/txnwatch-dev-ca.pem"
SERVER_PEM="$CERT_DIR/splunk-server.pem"

# Before M3's commit 9 the CA key lived in certs/, which Splunk mounts: move it out, keeping the same CA.
OLD_CA_KEY="$CERT_DIR/txnwatch-dev-ca.key"
if [ -e "$OLD_CA_KEY" ]; then
  mkdir -p "$CA_KEY_DIR"
  if [ -s "$CA_KEY" ]; then
    rm -f "$OLD_CA_KEY"
  else
    mv "$OLD_CA_KEY" "$CA_KEY"
  fi
  echo "Moved the dev CA's private key out of $CERT_DIR into $CA_KEY_DIR."
fi

# Splunk ships its own OpenSSL (the image has no system one). `splunk cmd openssl` can't be used here: it needs
# /opt/splunk/etc/splunk-launch.conf, which only exists after Splunk's own entrypoint has run. So: the binary itself,
# with Splunk's libraries on the path, and a minimal config file (the bundled default one isn't shipped).
work_conf="$(mktemp)"
printf '[req]\ndistinguished_name = dn\n[dn]\n' > "$work_conf"
openssl() { OPENSSL_CONF="$work_conf" LD_LIBRARY_PATH=/opt/splunk/lib /opt/splunk/bin/openssl "$@"; }
work=""
trap 'rm -rf "$work_conf" ${work:+"$work"}' EXIT

if [ -s "$CA_PEM" ] && [ -s "$CA_KEY" ] && [ -s "$SERVER_PEM" ]; then
  echo "Dev certificates already exist in $CERT_DIR: keeping them."
else
  echo "Creating the TxnWatch dev CA and the Splunk server certificate in $CERT_DIR ($DAYS days)"
  work="$(mktemp -d)"

  # The CA: may sign end-entity certificates only (pathlen 0).
  openssl req -quiet -x509 -newkey rsa:2048 -sha256 -nodes -days "$DAYS" \
    -keyout "$work/ca.key" -out "$work/ca.pem" \
    -subj "/O=TxnWatch/CN=TxnWatch local dev CA (not for production)" \
    -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
    -addext "keyUsage=critical,keyCertSign,cRLSign" \
    -addext "subjectKeyIdentifier=hash"

  # The server certificate. clientAuth too: splunkd also uses its serverCert when it connects as a client
  # (the KV store's internal connections, for one).
  openssl req -quiet -new -newkey rsa:2048 -sha256 -nodes \
    -keyout "$work/server.key" -out "$work/server.csr" \
    -subj "/O=TxnWatch/CN=splunk"
  cat > "$work/server.ext" <<'EOF'
basicConstraints = critical,CA:FALSE
keyUsage = critical,digitalSignature,keyEncipherment
extendedKeyUsage = serverAuth,clientAuth
subjectAltName = IP:127.0.0.1,DNS:localhost,DNS:splunk
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
EOF
  openssl x509 -req -sha256 -days "$DAYS" -in "$work/server.csr" \
    -CA "$work/ca.pem" -CAkey "$work/ca.key" -set_serial "0x$(openssl rand -hex 16)" \
    -extfile "$work/server.ext" -out "$work/server.crt"

  # Splunk's serverCert layout: certificate, then its private key, then the CA chain.
  cat "$work/server.crt" "$work/server.key" "$work/ca.pem" > "$work/splunk-server.pem"

  openssl verify -CAfile "$work/ca.pem" "$work/server.crt"

  mkdir -p "$CERT_DIR" "$CA_KEY_DIR"
  cp "$work/ca.key" "$CA_KEY"
  cp "$work/ca.pem" "$CA_PEM"
  cp "$work/splunk-server.pem" "$SERVER_PEM"
  chmod 600 "$CA_KEY" || true
fi

echo "Server certificate:"
openssl x509 -in "$SERVER_PEM" -noout -subject -enddate -ext subjectAltName
echo "Dev CA:"
openssl x509 -in "$CA_PEM" -noout -subject -enddate

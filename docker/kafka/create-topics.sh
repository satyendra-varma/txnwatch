#!/bin/sh
# Provisions TxnWatch's topics. Runs once per `docker compose up` and is idempotent.
# Apps never create topics: the broker has auto.create.topics.enable=false. In a bank this step
# belongs to the platform team or IaC (Terraform, Strimzi KafkaTopic, etc.); here it's a script.
set -eu

BOOTSTRAP_SERVER="${BOOTSTRAP_SERVER:-kafka:29092}"
TOPICS_CLI=/opt/kafka/bin/kafka-topics.sh

ensure_topic() {
  name="$1"
  partitions="$2"
  shift 2

  echo "Ensuring topic '$name' (partitions=$partitions, replication-factor=1)"
  "$TOPICS_CLI" --bootstrap-server "$BOOTSTRAP_SERVER" --create --if-not-exists \
    --topic "$name" --partitions "$partitions" --replication-factor 1 "$@"

  # --if-not-exists won't fix a topic that already exists with the wrong shape, so check it.
  actual=$("$TOPICS_CLI" --bootstrap-server "$BOOTSTRAP_SERVER" --describe --topic "$name" | grep -c "Partition: " || true)
  if [ "$actual" -ne "$partitions" ]; then
    echo "ERROR: topic '$name' has $actual partitions, expected $partitions. Recreate it: docker compose down -v" >&2
    exit 1
  fi
}

# 3 partitions: up to 3 consumers in M2's group can share the work; key = accountId keeps each
# account on one partition. Retention 3 days (longer than the 24h structuring window); 6-hour
# segments, because retention can only delete closed segments.
ensure_topic transactions 3 \
  --config retention.ms=259200000 \
  --config segment.ms=21600000

# Dead letters wait for a human, so they're kept longer (14 days). Low volume: one partition is
# one ordered list of failures.
ensure_topic transactions.dlq 1 \
  --config retention.ms=1209600000 \
  --config segment.ms=86400000

echo "Topics on the broker:"
"$TOPICS_CLI" --bootstrap-server "$BOOTSTRAP_SERVER" --list

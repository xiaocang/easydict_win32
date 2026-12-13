#!/usr/bin/env bash
set -euo pipefail

tract=$1
output=$2
mkdir -p "$output"
control=$(mktemp -d)
trap 'rm -rf "$control"' EXIT
contract=contracts/translation-cache.tract.yaml
evidence="tract-evidence/translation-cache.jsonl"
writer=translation.cache.entry_written
reader=translation.cache.entry_read
invariant=return_cached_translation_text_unchanged

# Keep the production contract intact. Add a when guard and a closure-sensitive
# rule to a temporary copy so real CI evidence can exercise both paths.
sed "/^  - id: $invariant$/a\\    when: \"exists($reader)\"" "$contract" > "$control/conditional.tract.yaml"
cat >> "$control/conditional.tract.yaml" <<YAML
rules:
  - id: require_cache_read_after_write
    when: "exists($writer)"
    requires: [$reader]
YAML

run_check() {
  local label=$1 expected=$2 format status file
  shift 2
  for format in text json; do
    file="$output/$label.$format"
    status=0
    "$tract" check "$@" --dialect-dir dialects --explain --format "$format" > "$file" || status=$?
    if [[ $status != "$expected" ]]; then
      cat "$file"
      printf '%s (%s): expected exit %s, got %s\n' "$label" "$format" "$expected" "$status" >&2
      return 1
    fi
  done
}

assert_diagnostic() {
  local label=$1 check=$2 state=$3 code=$4 event=$5 marker
  jq -e --arg check "$check" --arg state "$state" --arg code "$code" --arg event "$event" '
    .evidence[0].rules[] | select(.id == $check) |
    .status == "INSUF" and (.scopes | length == 1) and
    (.scopes[0].state == $state) and
    (.scopes[0].status == (if $state == "evaluated" then "INSUF" else null end)) and
    any(.diagnostics[]; .code == $code and (.event // "") == $event)
  ' "$output/$label.json" >/dev/null
  marker="[$code]"
  if ! grep -Fq "$marker" "$output/$label.text"; then
    printf '%s: expected text diagnostic %s\n' "$label" "$marker" >&2
    return 1
  fi
  printf '%s: %s / %s\n' "$label" "$state" "$code"
}

run_check dry-run 0 --dry-run "$contract"
jq -e --arg id "$invariant" '.scope == "translation.cache" and any(.checks[]; .id == $id)' "$output/dry-run.json" >/dev/null
run_check original 0 "$contract" "$evidence"
run_check conditional-baseline 0 "$control/conditional.tract.yaml" "$evidence"

jq -c --arg event "$reader" 'select(.name != $event)' "$evidence" > "$control/unexercised.jsonl"
jq -c --arg event "$writer" 'select(.name != $event)' "$evidence" > "$control/missing-event.jsonl"
jq -c --arg event "$reader" 'if .name == $event then del(.data.translated_text_fingerprint) else . end' "$evidence" > "$control/missing-field.jsonl"
jq -c 'select(.type != "close")' "$control/unexercised.jsonl" > "$control/missing-closure.jsonl"

# On a closed scope the auxiliary rule correctly fails if the read is absent.
# The guarded production invariant in that same scope is still unexercised.
run_check unexercised 1 "$control/conditional.tract.yaml" "$control/unexercised.jsonl"
run_check missing-event 2 "$control/conditional.tract.yaml" "$control/missing-event.jsonl"
run_check missing-field 2 "$control/conditional.tract.yaml" "$control/missing-field.jsonl"
run_check missing-closure 2 "$control/conditional.tract.yaml" "$control/missing-closure.jsonl"

assert_diagnostic unexercised "$invariant" not_matched CONDITION_UNMET ''
assert_diagnostic missing-event "$invariant" evaluated EVENT_NO_ORDER "$writer"
assert_diagnostic missing-field "$invariant" evaluated FIELD_MISSING "$reader"
assert_diagnostic missing-closure require_cache_read_after_write evaluated EVENT_ABSENT "$reader"
assert_diagnostic missing-closure require_cache_read_after_write evaluated CLOSURE_UNRELIABLE "$reader"

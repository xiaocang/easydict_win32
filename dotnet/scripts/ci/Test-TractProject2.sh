#!/usr/bin/env bash
set -euo pipefail

baseline=$1
candidate=$2
output=$3
mkdir -p "$output"
control=$(mktemp -d contracts/project2-control.XXXXXX)
trap 'rm -rf "$control"' EXIT
cp contracts/translation.behavior.yaml "$control/translation.behavior.yaml"
sed '/^spec: tract\/0.1$/a\
behavior_ref:\
  - translation.behavior.yaml#return_cached_translation_text_unchanged' \
  contracts/translation-cache.tract.yaml > "$control/cache.tract.yaml"

run() {
  local label=$1 expected=$2 status=0
  shift 2
  printf '%q ' "$@" > "$output/$label.command"
  printf '\n' >> "$output/$label.command"
  "$@" > "$output/$label.stdout" 2> "$output/$label.stderr" || status=$?
  printf '%s\n' "$status" > "$output/$label.exit"
  if [[ $status != "$expected" ]]; then
    printf '%s: expected exit %s, got %s\n' "$label" "$expected" "$status" >&2
    cat "$output/$label.stderr" >&2
    return 1
  fi
}

for format in text json; do
  run "baseline-$format" 0 "$baseline" check contracts/translation-cache.tract.yaml tract-evidence/translation-cache.jsonl --dialect-dir dialects --format "$format"
  run "candidate-$format" 0 "$candidate" check contracts/translation-cache.tract.yaml tract-evidence/translation-cache.jsonl --dialect-dir dialects --format "$format"
  cmp "$output/baseline-$format.stdout" "$output/candidate-$format.stdout"
  cmp "$output/baseline-$format.stderr" "$output/candidate-$format.stderr"
  run "bound-$format" 0 "$candidate" check "$control/cache.tract.yaml" tract-evidence/translation-cache.jsonl --dialect-dir dialects --format "$format"
  if [[ $format == json ]]; then
    jq -S 'del(.contract)' "$output/candidate-$format.stdout" > "$output/candidate-normalized.json"
    jq -S 'del(.contract)' "$output/bound-$format.stdout" > "$output/bound-normalized.json"
    cmp "$output/candidate-normalized.json" "$output/bound-normalized.json"
  else
    cmp "$output/candidate-$format.stdout" "$output/bound-$format.stdout"
  fi
  cmp "$output/candidate-$format.stderr" "$output/bound-$format.stderr"
done

run batch 0 "$candidate" check --contract contracts/translation.tract.yaml --contract "$control/cache.tract.yaml" --evidence tract-evidence/translation.jsonl --evidence tract-evidence/translation-cache.jsonl --dialect-dir dialects --format json
jq -e '.code == 0 and (.contracts | length == 2) and all(.contracts[]; .scope_absent == false and ([.evidence[] | select(.matched)] | length) == 1)' "$output/batch.stdout" > /dev/null

for format in text json; do
  run "coverage-$format" 2 "$candidate" coverage --behavior "$control/translation.behavior.yaml" --contract "$control/cache.tract.yaml" --evidence tract-evidence/translation-cache.jsonl --dialect-dir dialects --format "$format"
done
jq -e '.counts.VERIFIED == 1 and .counts.UNBOUND == 1' "$output/coverage-json.stdout" > /dev/null
grep -Fq VERIFIED "$output/coverage-text.stdout"
grep -Fq UNBOUND "$output/coverage-text.stdout"

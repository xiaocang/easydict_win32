#!/usr/bin/env bash
set -euo pipefail

baseline=$1
candidate=$2
evidence_root=$3
output=$4
mkdir -p "$output"

control=$(mktemp -d -p . tract-batch-control.XXXXXX)
trap 'rm -rf "$control"' EXIT

compat_contract="$control/translation-cache.tract.yaml"
awk '
  /^behavior_ref:/ { skip = 1; next }
  skip && /^  - / { next }
  skip { skip = 0 }
  { print }
' contracts/translation-cache.tract.yaml > "$compat_contract"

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
  run "baseline-single-$format" 0 "$baseline" check "$compat_contract" "$evidence_root/translation-cache.jsonl" --dialect-dir dialects --format "$format"
  run "candidate-single-$format" 0 "$candidate" check "$compat_contract" "$evidence_root/translation-cache.jsonl" --dialect-dir dialects --format "$format"

  if [[ $format == json ]]; then
    jq -S 'del(.contract)' "$output/baseline-single-$format.stdout" > "$output/baseline-single-normalized.json"
    jq -S 'del(.contract)' "$output/candidate-single-$format.stdout" > "$output/candidate-single-normalized.json"
    cmp "$output/baseline-single-normalized.json" "$output/candidate-single-normalized.json"
  else
    cmp "$output/baseline-single-$format.stdout" "$output/candidate-single-$format.stdout"
  fi
  cmp "$output/baseline-single-$format.stderr" "$output/candidate-single-$format.stderr"
done

contract_args=()
for contract in contracts/*.tract.yaml; do
  # Quick-result jitter evidence is produced by the UI Automation workflow,
  # not by the core/WinUI tract-evidence job.
  if [[ $contract == contracts/quick-result-jitter.tract.yaml ]]; then
    continue
  fi
  contract_args+=(--contract "$contract")
done
evidence_args=()
for evidence in "$evidence_root"/*.jsonl; do
  evidence_args+=(--evidence "$evidence")
done

run batch 0 "$candidate" check "${contract_args[@]}" "${evidence_args[@]}" --dialect-dir dialects --format json
jq -e '
  (.contracts | length > 0)
  and all(.contracts[];
    .scope_absent == false
    and ([.evidence[] | select(.matched)] | length == 1)
    and ([.evidence[] | select(.matched) | .report.code] == [0])
  )
' "$output/batch.stdout" > /dev/null
run batch-text 0 "$candidate" check "${contract_args[@]}" "${evidence_args[@]}" --dialect-dir dialects --format text

behavior_args=()
for behavior in contracts/*.behavior.yaml; do
  if [[ $behavior == contracts/quick-result-jitter.behavior.yaml ]]; then
    continue
  fi
  behavior_args+=(--behavior "$behavior")
done

run coverage 0 "$candidate" coverage "${behavior_args[@]}" "${contract_args[@]}" "${evidence_args[@]}" --dialect-dir dialects --format json
jq -e '
  ([.behaviors[].id] | sort) as $ids
  | $ids == ([
      "automatic_prompt_preserves_language_pair",
      "explicit_prompt_preserves_source_language",
      "explicit_prompt_preserves_target_language",
      "new_worker_uses_current_proxy",
      "exclude_copilot_from_long_document_selection",
      "cancelled_sign_out_keeps_signed_in_controls",
      "failed_sign_out_keeps_signed_in_controls",
      "successful_sign_out_restores_signed_out_controls",
      "authenticated_model_picker_requires_models",
      "device_code_visible_only_while_authorizing",
      "confirm_profile_follows_configuration_fields",
      "device_code_copy_feedback_matches_clipboard_result",
      "correction_prompt_preserves_language_and_format",
      "context_prompt_preserves_refinement_inputs",
      "preserve_saved_result_text",
      "preserve_unedited_service_configuration",
      "avoid_rewriting_unchanged_settings_file",
      "return_successful_translation_text_unchanged",
      "return_cached_translation_text_unchanged"
    ] | sort)
  and ([.behaviors[] | select(.state != "VERIFIED")] | length == 0)
  and (.counts.VIOLATED // 0) == 0
  and (.counts.INSUFFICIENT // 0) == 0
  and (.counts.UNEXERCISED // 0) == 0
  and (.counts.UNBOUND // 0) == 0
' "$output/coverage.stdout" > /dev/null
run coverage-text 0 "$candidate" coverage "${behavior_args[@]}" "${contract_args[@]}" "${evidence_args[@]}" --dialect-dir dialects --format text

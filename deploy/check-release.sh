#!/usr/bin/env bash
# Called on full, credential-free checkouts of the public repository.
set -euo pipefail
[[ $GITHUB_EVENT_NAME == push && $GITHUB_REF_TYPE == tag ]]
[[ $GITHUB_REPOSITORY == fengb3/LLMGateway && $GITHUB_ACTOR == fengb3 && $GITHUB_TRIGGERING_ACTOR == fengb3 ]]
n='(0|[1-9][0-9]*)'
pattern="^v($n\\.$n\\.$n)(-rc\\.[1-9][0-9]*)?$"
[[ $GITHUB_REF_NAME =~ $pattern ]]
base=${BASH_REMATCH[1]}
tag="refs/tags/$GITHUB_REF_NAME"
branch="refs/heads/release/$base"
[[ $GITHUB_REF == "$tag" && $(git rev-parse HEAD) == "$GITHUB_SHA" ]]

# Recheck live refs even on reruns. Prefer the peeled commit for annotated tags.
refs=$(git ls-remote origin "$tag" "$tag^{}" "$branch" refs/heads/main)
ref_sha() { awk -v ref="$1" '$2 == ref {print $1}' <<< "$refs"; }
peeled=$(ref_sha "$tag^{}")
[[ ${peeled:-$(ref_sha "$tag")} == "$GITHUB_SHA" ]]
if [[ $(ref_sha "$branch") != "$GITHUB_SHA" ]]; then
  main=$(ref_sha refs/heads/main)
  [[ -n $main ]]
  git merge-base --is-ancestor "$GITHUB_SHA" "$main"
fi
printf '%s\n' "${GITHUB_REF_NAME#v}"

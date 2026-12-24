#!/usr/bin/env bash
# Offline fixtures. No tags, branches or remotes are created or changed.
set -euo pipefail
export GITHUB_REPOSITORY=fengb3/LLMGateway GITHUB_ACTOR=fengb3 GITHUB_TRIGGERING_ACTOR=fengb3
export GITHUB_REF_TYPE=tag GITHUB_EVENT_NAME=push
export GITHUB_SHA
GITHUB_SHA=$(git rev-parse HEAD)
# A different commit for a stale release tip, outside the tested history path.
other=0000000000000000000000000000000000000000
git() {
  if [[ $1 == ls-remote ]]; then
    printf '%s\n' "$fixture"
  else
    command git "$@"
  fi
}
export -f git
export fixture
expect() {
  local want=$1 tag=$2 got
  fixture=$3
  shift 3
  export GITHUB_REF_NAME="$tag" GITHUB_REF="refs/tags/$tag"
  if got=$(env "$@" bash deploy/check-release.sh); then
    [[ $want == allow && $got == "${tag#v}" ]]
  else
    [[ $want == deny ]]
  fi
}
version=v0.1.0
rc=$version-rc.1
release="$GITHUB_SHA refs/heads/release/0.1.0"
live="$GITHUB_SHA refs/tags/$version"
valid="$live
$release"
expect allow "$version" "$valid"
expect allow "$rc" "$other refs/tags/$rc
$GITHUB_SHA refs/tags/$rc^{}
$release"
expect allow "$version" "$live
$GITHUB_SHA refs/heads/main"
expect deny "$version" "$live
$other refs/heads/release/0.1.0"
expect deny "$version" "$live
$GITHUB_SHA refs/heads/release/0.1.1"
expect deny "$version" "$release"
expect deny "$version" "$other refs/tags/$version
$release"
for key in GITHUB_ACTOR GITHUB_TRIGGERING_ACTOR GITHUB_REPOSITORY GITHUB_REF_TYPE GITHUB_EVENT_NAME; do
  expect deny "$version" "$valid" "$key=other"
done
expect deny "$version" "$valid" GITHUB_EVENT_NAME=pull_request
for tag in v00.1.0 v0.1.0-rc.0 v0.1.0-rc.01 v0.1.0-dev v0.1.0/rc v0x1x0; do
  expect deny "$tag" "$GITHUB_SHA refs/tags/$tag
$GITHUB_SHA refs/heads/main"
done
echo 'Release gate fixtures passed.'

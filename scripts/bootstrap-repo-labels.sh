#!/usr/bin/env bash
set -euo pipefail

if [[ "${CLEAR_ENV_TOKENS:-0}" == "1" ]]; then
  unset GH_TOKEN GITHUB_TOKEN GITHUB_PERSONAL_ACCESS_TOKEN
fi

REPO="${1:-}"
REPO_ARGS=()
if [[ -n "$REPO" ]]; then
  REPO_ARGS=(--repo "$REPO")
fi

gh label create "agent:spec" --color "1D76DB" --description "Trigger agent to draft a spec under specs/ and acceptance tests" --force "${REPO_ARGS[@]}"
gh label create "agent:build" --color "0E8A16" --description "Trigger agent to implement approved spec until tests pass" --force "${REPO_ARGS[@]}"
gh label create "agent:fix" --color "D93F0B" --description "Trigger agent to reproduce bug with a test and fix it" --force "${REPO_ARGS[@]}"
gh label create "needs-human" --color "B60205" --description "Automated attempts exhausted or blocked; requires human review" --force "${REPO_ARGS[@]}"
gh label create "needs-human-review" --color "D4C5F9" --description "An agent pushed code to this PR; a person must review it before merge" --force "${REPO_ARGS[@]}"
gh label create "human:allow-test-removal" --color "FBCA04" --description "Authorize intentional reduction in net test count on this PR" --force "${REPO_ARGS[@]}"

echo "Factory labels provisioned."

#!/usr/bin/env bash
# Refuses to build a release from anything but a commit of main that passed CI. Run by both release workflows before anything is built;
# deploy/sign-release.ps1 checks the same again on the signing workstation, because a workflow file comes from the tag itself.
#
# Environment: GH_TOKEN, GITHUB_REPOSITORY, GITHUB_SHA (the commit of the tag). Needs the permissions contents: read and actions: read.
set -Eeuo pipefail

fail() { echo "::error::$*"; exit 1; }

[[ "${GITHUB_SHA:-}" =~ ^[0-9a-f]{40}$ ]] || fail "GITHUB_SHA is not a commit"
# identical: the commit is the head of main; behind: main is further.
status="$(gh api "repos/$GITHUB_REPOSITORY/compare/main...$GITHUB_SHA" --jq .status)"
[[ "$status" == identical || "$status" == behind ]] || fail "Commit $GITHUB_SHA is not on main ($status). Tag a commit of main."
passed="$(gh api "repos/$GITHUB_REPOSITORY/actions/workflows/ci.yml/runs?head_sha=$GITHUB_SHA&branch=main&event=push&status=success" --jq .total_count)"
[[ "$passed" =~ ^[1-9][0-9]*$ ]] || fail "CI has not passed on main for commit $GITHUB_SHA. Wait for it, then run this workflow again."
echo "Commit $GITHUB_SHA is on main and passed CI."

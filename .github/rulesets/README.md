# Repository Rulesets

This directory stores versioned GitHub Repository Ruleset definitions for `blakebill/dart`.

## `main-branch-protection.json`

Protects `refs/heads/main` by:

- Blocking branch deletion (`deletion`) and force pushes (`non_fast_forward`).
- Requiring pull requests before merging (`pull_request`).
- Requiring the `CI Gate` status check from GitHub Actions (`integration_id: 15368`), which aggregates all upstream jobs in `.github/workflows/ci.yml` so matrix or runner changes do not require ruleset edits.

## Prerequisites

1. Merge the `.github/workflows/ci.yml` `ci-gate` job into `main` and confirm `CI Gate` has reported at least once on `main`.
2. Authenticate `gh` with a repository administrator token (`repo` / **Administration: Read and write** permission).

## Apply (Create Ruleset)

```bash
gh api \
  --method POST \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  /repos/blakebill/dart/rulesets \
  --input .github/rulesets/main-branch-protection.json
```

## Update an Existing Ruleset

Find the ruleset ID and update it in place:

```bash
RULESET_ID="$(gh api /repos/blakebill/dart/rulesets --jq '.[] | select(.name == "Main branch protection") | .id')"
gh api \
  --method PUT \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  "/repos/blakebill/dart/rulesets/${RULESET_ID}" \
  --input .github/rulesets/main-branch-protection.json
```

## Verify Active Rulesets

```bash
gh api \
  -H "Accept: application/vnd.github+json" \
  -H "X-GitHub-Api-Version: 2022-11-28" \
  /repos/blakebill/dart/rulesets
```

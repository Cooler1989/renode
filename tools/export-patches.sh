#!/usr/bin/env bash

set -euo pipefail

usage() {
    printf 'Usage: %s DESTINATION [BASE_BRANCH]\n' "$(basename "$0")"
    printf '\nExport non-merge commits in BASE_BRANCH..HEAD as git-am patches.\n'
    printf 'BASE_BRANCH defaults to master. Run from the source Git repository.\n'
    printf 'The destination directory is created if needed.\n'
}

if [[ $# -eq 1 && ( $1 == "--help" || $1 == "-h" ) ]]; then
    usage
    exit 0
fi

if [[ $# -lt 1 || $# -gt 2 || -z $1 ]]; then
    usage >&2
    exit 1
fi

destination=$1
base_branch=${2:-master}
base_commit=$(git rev-parse --verify --end-of-options "${base_branch}^{commit}")
head_commit=$(git rev-parse --verify HEAD)

mkdir -p -- "$destination"
git format-patch --output-directory "$destination" "${base_commit}..${head_commit}" --
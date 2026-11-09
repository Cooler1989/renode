#!/usr/bin/env bash

set -euo pipefail

usage() {
    printf 'Usage: %s DESTINATION [BASE_BRANCH]\n' "$(basename "$0")"
    printf '\nExport non-merge commits in BASE_BRANCH..HEAD as git-am patches.\n'
    printf 'BASE_BRANCH defaults to master. Run from the source Git repository.\n'
    printf 'The destination directory is created if needed.\n'
    printf 'Commits already present in destination patches are skipped.\n'
    printf 'Existing files are never overwritten.\n'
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
shopt -s nullglob
declare -A existing_commits
for patch in "$destination"/*.patch; do
    if read -r marker commit remainder < "$patch" && [[ $marker == From && $commit =~ ^[[:xdigit:]]{40,64}$ ]]; then
        existing_commits["$commit"]=1
    fi
done

temporary_directory=$(mktemp -d)
trap 'rm -rf -- "$temporary_directory"' EXIT
git format-patch --no-cover-letter --no-zero-commit --output-directory "$temporary_directory" "${base_commit}..${head_commit}" -- > /dev/null

for patch in "$temporary_directory"/*.patch; do
    read -r marker commit remainder < "$patch"
    if [[ ${existing_commits[$commit]:-} == 1 ]]; then
        continue
    fi

    target="$destination/$(basename "$patch")"
    if [[ -e $target || -L $target ]]; then
        printf 'Cannot export commit %s: %s already exists.\n' "$commit" "$target" >&2
        exit 1
    fi

    cp -- "$patch" "$target"
    printf '%s\n' "$target"
    existing_commits["$commit"]=1
done
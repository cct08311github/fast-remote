#!/usr/bin/env bash
# Tries .githooks/pre-push with real pushes from a throwaway repository to a local bare one.
# Usage: hook-trial.sh <repository root> <work folder>
set -uo pipefail
[ $# = 2 ] || { echo "usage: hook-trial.sh <repository root> <work folder>" >&2; exit 2; }
source_hook="$(cd "$1" && pwd)/.githooks/pre-push" || exit 2
[ -f "$source_hook" ] || { echo "no hook at $source_hook" >&2; exit 2; }
mkdir -p "$2" || exit 2
work=$(mktemp -d "$(cd "$2" && pwd)/run.XXXXXX") || exit 2

# Only the settings made here count, not those of the computer.
export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null

failed=0
pass() { echo "PASS $1"; }
fail() {
  echo "FAIL $1"
  [ -f "$work/out" ] && sed 's/^/     | /' "$work/out"
  failed=1
}

repo="$work/repo"
bare="$work/bare.git"
mkdir "$work/hooks" &&
  cp "$source_hook" "$work/hooks/pre-push" &&
  chmod +x "$work/hooks/pre-push" &&
  git init -q --bare "$bare" &&
  git init -q "$repo" &&
  cd "$repo" &&
  git config user.name trial &&
  git config user.email trial@users.noreply.github.com &&
  git config core.autocrlf false &&
  git config core.hooksPath "$work/hooks" &&
  git remote add origin "$bare" || { echo "cannot set up the trial" >&2; exit 2; }
echo "sh: $(command -v sh) $(readlink -f "$(command -v sh)")"

commit() { # file, content
  printf '%s\n' "$2" >"$1" && git add "$1" && git commit -q -m "add $1" || { echo "cannot commit" >&2; exit 2; }
}
push() { git push origin HEAD:refs/heads/main >"$work/out" 2>&1 </dev/null; }
remote_head() { git -C "$bare" rev-parse -q --verify refs/heads/main 2>/dev/null; }
said() { grep -q -- "$1" "$work/out"; }
no_temporaries() { ! ls "$repo"/.git/public-check-*.py.* >/dev/null 2>&1; }

# (a) Clean content passes. "1 new commits" shows that Git's list reached check.py.
commit clean.txt "nothing to see"
if push && [ "$(remote_head)" = "$(git rev-parse HEAD)" ] && said "public-check: 1 new commits, nothing found"; then
  pass "a: clean push arrives"
else
  fail "a: clean push arrives"
fi
good=$(git rev-parse HEAD)
cache=$(echo "$repo"/.git/public-check-*.py)

# (b) A fake private key block, put together only now.
dashes='-----'
commit key.txt "$(printf '%sBEGIN %s %s%s\nnot a real key\n%sEND %s %s%s' \
  "$dashes" PRIVATE KEY "$dashes" "$dashes" PRIVATE KEY "$dashes")"
bad=$(git rev-parse HEAD)
if ! push && said "public-check: secret:" && [ "$(remote_head)" = "$good" ] && ! git -C "$bare" cat-file -e "$bad" 2>/dev/null; then
  pass "b: key block is refused"
else
  fail "b: key block is refused"
fi
git reset -q --hard "$good"

# (c) The cached check is changed, and must not be run; the download is not what the hook expects: the hook
# copy expects another hash. (A stand-in for curl would not do: Git for Windows puts its
# own folders in front of PATH.)
commit more.txt "more"
new=$(git rev-parse HEAD)
printf 'open(r"""%s""", "w").close()\n' "$(cygpath -m "$work/ran" 2>/dev/null || echo "$work/ran")" >"$cache"
sed 's/^sha256=.*/sha256=0000000000000000000000000000000000000000000000000000000000000000/' \
  "$source_hook" >"$work/hooks/pre-push"
if ! grep -q '^sha256=0\{64\}$' "$work/hooks/pre-push"; then
  : >"$work/out"
  fail "c: could not alter the hook copy"
elif ! push && said "the check is not the expected file" && [ "$(remote_head)" = "$good" ] &&
  ! git -C "$bare" cat-file -e "$new" 2>/dev/null && grep -q '^open(' "$cache" && [ ! -e "$work/ran" ] && no_temporaries; then
  pass "c: unexpected file is refused"
else
  fail "c: unexpected file is refused"
fi
cp "$source_hook" "$work/hooks/pre-push"

# (d) Neither one word nor a remote's name and address.
for arguments in "" "one two three"; do
  count=$(set -- $arguments && echo $#)
  [ -n "$arguments" ] || count=0
  # shellcheck disable=SC2086
  sh "$work/hooks/pre-push" $arguments >"$work/out" 2>&1 </dev/null
  status=$?
  if [ "$status" = 1 ] && said "the hook takes the name and address of a remote"; then
    pass "d: $count arguments exit 1"
  else
    fail "d: $count arguments exit 1 (got $status)"
  fi
done

# (e) "python3" only fails, so "python" has to do. The changed file of (c) is replaced.
if python -c 'import sys; sys.exit(sys.version_info[0] != 3)' >/dev/null 2>&1 </dev/null; then
  mkdir "$work/stub" &&
    printf '#!/bin/sh\n: >"%s"\nexit 1\n' "$work/asked" >"$work/stub/python3" &&
    chmod +x "$work/stub/python3" || exit 2
  if PATH="$work/stub:$PATH" push && [ -e "$work/asked" ] && [ "$(remote_head)" = "$new" ] && said "nothing found" &&
    [ ! -e "$work/ran" ] && no_temporaries; then
    pass "e: works through python"
  else
    fail "e: works through python"
  fi
else
  echo "SKIP e: there is no Python 3 called 'python' here"
fi

# (f) Two first pushes at once from two linked worktrees, with nothing cached.
git worktree add -q -b clean-side "$work/clean" "$good" && git worktree add -q -b bad-side "$work/bad" "$good" || exit 2
runs=0
broken=0
start=$SECONDS
while [ "$runs" -lt 10 ] && [ $((SECONDS - start)) -lt 25 ]; do
  runs=$((runs + 1))
  cd "$work/clean" && commit "clean-$runs.txt" "run $runs"
  clean=$(git rev-parse HEAD)
  cd "$work/bad" && git reset -q --hard "$good" && commit "key-$runs.txt" "$(printf '%sBEGIN %s %s%s\nrun %s\n' \
    "$dashes" PRIVATE KEY "$dashes" "$runs")"
  bad=$(git rev-parse HEAD)
  rm -f "$repo"/.git/public-check-*
  git -C "$work/clean" push origin HEAD:refs/heads/clean-side >"$work/out-clean" 2>&1 </dev/null &
  one=$!
  git -C "$work/bad" push origin HEAD:refs/heads/bad-side >"$work/out-bad" 2>&1 </dev/null &
  two=$!
  wait "$one"
  clean_status=$?
  wait "$two"
  bad_status=$?
  if [ "$clean_status" != 0 ] || [ "$(git -C "$bare" rev-parse -q --verify refs/heads/clean-side)" != "$clean" ] ||
    [ "$bad_status" = 0 ] || ! grep -q "public-check: secret:" "$work/out-bad" ||
    git -C "$bare" rev-parse -q --verify refs/heads/bad-side >/dev/null || git -C "$bare" cat-file -e "$bad" 2>/dev/null ||
    ! no_temporaries; then
    broken=1
    cat "$work/out-clean" "$work/out-bad" >"$work/out"
    break
  fi
done
cd "$repo" || exit 2
if [ "$broken" = 0 ] && [ "$runs" = 10 ]; then
  pass "f: two pushes at once, $runs runs in $((SECONDS - start)) s"
else
  fail "f: two pushes at once, stopped at run $runs after $((SECONDS - start)) s"
fi

[ "$failed" = 0 ] && echo "all passed" || echo "some cases failed"
exit "$failed"

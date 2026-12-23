#!/usr/bin/env bash
# Walks every gallery page through the gallery's socket, as a user would: for
# each sidebar group, open it, and for each of its entries, click it, check the
# page title says its name, and write a screenshot (the gallery's own command).
# The pages are read from the sidebar itself; ui.click scrolls an entry below
# the sidebar's fold into view before it clicks it.
#
# Start the gallery with its socket on:
#
#     BIBUI_SOCKET=1 dotnet run --project samples/component-gallery
#
# (BIBUI_AGENT_CURSOR=off draws no agent cursor over it.) Then, in another shell:
#
#     samples/component-gallery/test_all_pages.sh [socket]
#
# With no socket, the running gallery's. bibui-cli is the one on the PATH, or
# is published once from tools/bibui-cli. Screenshots go to
# gallery-test-screenshots/ beside this script, or $GALLERY_SCREENSHOTS.
set -uo pipefail

here=$(cd "$(dirname "$0")" && pwd)
repo=$(cd "$here/../.." && pwd)
shots=${GALLERY_SCREENSHOTS:-$here/gallery-test-screenshots}
mkdir -p "$shots"

bin=$(command -v bibui-cli || true)
if [ -z "$bin" ]; then
  bin=$repo/tools/bibui-cli/bin/aot/bibui-cli
  [ -x "$bin" ] || dotnet publish "$repo/tools/bibui-cli" -c Release -o "$repo/tools/bibui-cli/bin/aot" >/dev/null || exit 1
fi
if [ $# -gt 0 ]; then target=(--socket "$1"); else target=(--app component-gallery); fi
cli() { "$bin" "${target[@]}" "$@"; }

# The ids of the boxes whose id starts with $1, in tree order.
ids() { cli ui.tree 2>/dev/null | grep -o '^ *box #[^ ]*' | sed 's/^ *box #//' | grep "^$1"; }
# The open group's entries: nav-<route>, not the groups or the menu button.
entries() { ids nav- | grep -v -e '^nav-group-' -e '^nav-menu$'; }

"$bin" list >/dev/null || exit 1
printf '=== Component Gallery: every page ===\n  Screenshots: %s\n\n' "$shots"

# A window too narrow for the sidebar folds it behind the menu button, which
# shows it again; each click on a page folds it away.
unfold() {
  if cli 'ui.tree nav-menu 0' >/dev/null 2>&1 && ! cli 'ui.tree sidebar-scroll 0' >/dev/null 2>&1; then
    cli 'ui.click nav-menu' >/dev/null
  fi
}

routes=0
failures=()
unfold
for group in $(ids nav-group-); do
  unfold
  # One group is open at a time, so its entries are the pages in the tree. With
  # none, the click closed it (it was open already), and a second opens it.
  cli "ui.click $group" >/dev/null
  pages=$(entries)
  if [ -z "$pages" ]; then cli "ui.click $group" >/dev/null; pages=$(entries); fi

  for entry in $pages; do
    route=${entry#nav-}
    routes=$((routes + 1))
    printf '  %-22s ' "$route"
    unfold
    if ! why=$(cli "ui.click $entry" 2>&1 >/dev/null); then
      echo "FAIL ($why)"; failures+=("$route: $why"); continue
    fi
    shown=$(cli 'ui.tree page-title' | grep -o '"[^"]*"' | head -1 | tr -d '"')
    if [ "$shown" != "$route" ]; then
      echo "FAIL (the page shows '$shown')"; failures+=("$route: the page shows '$shown'"); continue
    fi
    if ! why=$(cli "screenshot \"$shots/$route.png\"" 2>&1 >/dev/null); then
      echo "FAIL ($why)"; failures+=("$route: $why"); continue
    fi
    echo PASS
  done
done

printf '\n=== Results: %d passed, %d failed ===\n' $((routes - ${#failures[@]})) ${#failures[@]}
for f in "${failures[@]}"; do echo "  ✗ $f"; done
[ ${#failures[@]} -eq 0 ]

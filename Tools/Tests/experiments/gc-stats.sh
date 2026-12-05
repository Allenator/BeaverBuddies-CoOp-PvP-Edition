# Whether the game's collector (Boehm, in Mono) writes its own statistics when asked at startup: one copy launched with
# GC_PRINT_STATS=1 (BB_GC_STATS=verbose: GC_PRINT_VERBOSE_STATS) and GC_LOG_FILE, at the main menu and then with a copy of
# the pinned big save (BB_BIG_SAVE) loaded alone, with the harness's own heap after a full collection (heap) beside the
# log's last lines. If the log has the heap in use after each collection, a game can be measured with no mod in it at all
settlement="Harness Stats $(date +%Hh%M%S)"
src=$(copy_save "$settlement" Stats) || { fail "a saved game to load" "none pinned at BB_BIG_SAVE, and no BB_LEAK_SAVE"; return; }
echo "  the save: $src"
gclog="$BB_TEST_DIR/gc-stats-host.log"
[ -f "${gclog:?}" ] && rm -- "$gclog"
stats=GC_PRINT_STATS=1
[ "${BB_GC_STATS:-}" == verbose ] && stats=GC_PRINT_VERBOSE_STATS=1
export BB_GAME_ENV_HOST="$stats GC_LOG_FILE=$gclog"
bb_close
bb_launch host || { fail "the copy starts" "no main menu"; return; }
sleep 3
echo "  at the main menu: $(said host heap)"
if [ -s "$gclog" ]; then pass "the collector writes its log ($(wc -l < "$gclog" | tr -d ' ') lines at the main menu)"
else fail "the collector writes its log" "nothing at $gclog"; fi
send host "loadsave $settlement|Stats"
for ((i = 0; i < 20; i++)); do grep -aq "Loading saved game" "$(bb_log host)" && break; sleep 1; done
grep -aq "Loading saved game" "$(bb_log host)" || send host "click ConfirmButton"
wait_for_watch host "Load time" 180 || { fail "the save loads" "never ended"; return; }
sleep 5; send host dismiss; sleep 1
before=$(wc -l < "$gclog" 2>/dev/null | tr -d ' ')
echo "  the save loaded: $(said host heap)"
sleep 2
echo "  the collector's log: $(wc -l < "$gclog" 2>/dev/null | tr -d ' ') lines, ${before:-0} before the harness's collection; its last 25:"
tail -25 "$gclog" 2>/dev/null | cut -c1-200 | sed 's/^/    /'
bb_close

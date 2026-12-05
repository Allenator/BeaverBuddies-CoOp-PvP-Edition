# A measurement, not a check: what incremental garbage collection does to a hosted game the size of a real one, and
# whether an earlier game kept in memory changes that. The pinned big save (BB_BIG_SAVE) hosted through its lobby and
# joined, played at speed 7 for BB_GC_SECONDS (1200), one arm a run:
#   BB_INC=off      the game as it ships
#   BB_INC=boot     BB_GAME is a copy of the app with gc-max-time-slice=3 in its boot.config (the caller sets BB_GAME)
#   BB_INC=runtime  the harness switches it on in the runtime as the mod starts (BB_INC_GC=1, HarnessStarter)
#   BB_HOST_STATE=kept   the host as it is: its lobby's game usually stays in memory
#   BB_HOST_STATE=clean  the host takes each replaced game apart and reserves the stray constant's address
#                        (BB_DISMANTLE=3 BB_RESERVE_HOT=1), so it holds one game, as its guest does
# BB_GC_DIVISOR sets the collector's GC_FREE_SPACE_DIVISOR on both copies, for more collections in the same time.
# Prints each copy's frames over BB_HITCH_MS (33) and its pace, takes a census of the heap by type at the end (two
# WorldBlock arrays a game), and keeps both logs and both collector logs under BB_INCGC_OUT/<arm> for a closer look
mode=${BB_INC:-off}; state=${BB_HOST_STATE:-kept}
label="$mode-$state${BB_GC_DIVISOR:+-div$BB_GC_DIVISOR}"
settlement="Harness Inc $(date +%Hh%M%S)"
src=$(copy_save "$settlement" Inc) || { fail "a saved game to load" "none pinned at BB_BIG_SAVE, and no BB_LEAK_SAVE"; return; }
out="${BB_INCGC_OUT:-$BB_TEST_DIR/inc-gc}/$label"
mkdir -p "$out"
echo "  arm $label; the save: $src; the game: $BB_GAME; kept under $out"
hostgc="$BB_TEST_DIR/inc-gc-host.log"; clientgc="$BB_TEST_DIR/inc-gc-client.log"
[ -f "${hostgc:?}" ] && rm -- "$hostgc"
[ -f "${clientgc:?}" ] && rm -- "$clientgc"
export BB_HITCH_MS=${BB_HITCH_MS:-33}
common=
[ "$mode" == runtime ] && common="BB_INC_GC=1"
[ -n "${BB_GC_DIVISOR:-}" ] && common="$common GC_FREE_SPACE_DIVISOR=$BB_GC_DIVISOR"
export BB_GAME_ENV="$common"
export BB_GAME_ENV_HOST="GC_PRINT_STATS=1 GC_LOG_FILE=$hostgc"
[ "$state" == clean ] && BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_DISMANTLE=3 BB_RESERVE_HOT=1"
export BB_GAME_ENV_CLIENT="GC_PRINT_STATS=1 GC_LOG_FILE=$clientgc"
inc_gc_done() {
    local inst
    for inst in host client; do
        [ -f "$(bb_log $inst)" ] && cp "$(bb_log $inst)" "$out/$inst.log"
    done
    [ -f "$hostgc" ] && cp "$hostgc" "$out/host-gc.log"
    [ -f "$clientgc" ] && cp "$clientgc" "$out/client-gc.log"
    bb_close
    unset BB_HITCH_MS BB_GAME_ENV BB_GAME_ENV_HOST BB_GAME_ENV_CLIENT
}
bb_close
bb_launch host || { fail "the host starts" "no main menu"; inc_gc_done; return; }
bb_launch client || { fail "the guest starts" "no main menu"; inc_gc_done; return; }
bb_stack_windows
[ "$mode" == runtime ] && for inst in host client; do
    echo "  $inst: $(grep -a "\[Test\] incremental switch" "$(bb_log $inst)" | tail -1 | sed 's/.*\[Test\] //' | cut -c1-260)"
done
host_saved_game "$settlement" Inc && pass "the guest joins the saved game" || { fail "the guest joins the saved game" "$HOSTED_WHY"; inc_gc_done; return; }
sleep 5
send host dismiss; send client dismiss; sleep 2
send host mem; send client mem
sleep 2
# macOS's wc pads the count with spaces
hn=$(wc -l < "$(bb_log host)" | tr -d ' '); cn=$(wc -l < "$(bb_log client)" | tr -d ' ')
hg=$(wc -l < "$hostgc" 2>/dev/null | tr -d ' '); cg=$(wc -l < "$clientgc" 2>/dev/null | tr -d ' ')
send host "play 7"
alive=1
for ((t = 0; t < ${BB_GC_SECONDS:-1200}; t += 60)); do
    sleep 60
    if [ -z "$(bb_pid host)" ] || [ -z "$(bb_pid client)" ]; then alive=0; break; fi
    send host mem; send client mem
done
if [ $alive -eq 1 ]; then pass "both copies played ${BB_GC_SECONDS:-1200} s at speed 7"
else fail "both copies played ${BB_GC_SECONDS:-1200} s at speed 7" "a copy closed after about $t s (host pid '$(bb_pid host)', guest pid '$(bb_pid client)')"; fi
send host "play 0"; sleep 3
ht=$(wc -l < "$(bb_log host)" | tr -d ' '); ct=$(wc -l < "$(bb_log client)" | tr -d ' ')
printf 'label=%s\nmode=%s\nstate=%s\nseconds=%s\nhost_from=%s\nhost_to=%s\nclient_from=%s\nclient_to=%s\nhost_gc_from=%s\nclient_gc_from=%s\nalive=%s\ngame=%s\n' \
    "$label" "$mode" "$state" "${BB_GC_SECONDS:-1200}" "$hn" "$ht" "$cn" "$ct" "${hg:-0}" "${cg:-0}" "$alive" "$BB_GAME" > "$out/meta.txt"
for inst in host client; do
    from=$([ $inst == host ] && echo "$hn" || echo "$cn")
    log=$(bb_log $inst)
    inc=$(grep -a "\[Hitch\] Incremental GC:" "$log" | tail -1 | sed 's/.*Incremental GC: //')
    all=$(tail -n +"$from" "$log" | grep -aE "\[Hitch\] [0-9]+ ms frame" | sed -E 's/.*\[Hitch\] ([0-9]+) ms.*/\1/' | sort -n)
    gcs=$(tail -n +"$from" "$log" | grep -aE "\[Hitch\] [0-9]+ ms frame at tick [0-9]+: [1-9][0-9]* GC" | sed -E 's/.*\[Hitch\] ([0-9]+) ms.*/\1/' | sort -n)
    over50=$(echo "$all" | awk '$1 >= 50' | grep -c .); over100=$(echo "$all" | awk '$1 >= 100' | grep -c .); over200=$(echo "$all" | awk '$1 >= 200' | grep -c .)
    n=$(echo "$gcs" | grep -c .)
    med=$(echo "$gcs" | awk 'NF { a[++n] = $1 } END { if (n) print a[int((n + 1) / 2)] }')
    ticks=$(tail -n +"$from" "$log" | grep -aEo "Tick [0-9]+ IO done" | sed -n '1p;$p' | grep -oE "[0-9]+" | tr '\n' ' ')
    echo "  $inst (incremental $inc): frames over ${BB_HITCH_MS} ms $(echo "$all" | grep -c .), over 50 ms $over50, over 100 ms $over100, over 200 ms $over200, longest $(echo "$all" | tail -1) ms; with a collection $n, median ${med:-0} ms, longest $(echo "$gcs" | tail -1) ms; ticks $ticks"
    tail -n +"$from" "$log" | grep -aE "\[Test\] mem:" | sed -n '1p;$p' | sed 's/.*\[Test\] /    /' | cut -c1-200
done
# The census: full collections, then the heap by type, on each copy that's still there
for inst in host client; do
    [ -n "$(bb_pid $inst)" ] || continue
    before=$(grep -ac "\[Test\] heaptypes:" "$(bb_log $inst)")
    send $inst heaptypes
    for ((i = 0; i < 120; i++)); do [ "$(grep -ac "\[Test\] heaptypes:" "$(bb_log $inst)")" -gt "$before" ] && break; sleep 0.5; done
    echo "  $inst census: $(grep -a "\[Test\] heaptypes:" "$(bb_log $inst)" | tail -1 | sed 's/.*heaptypes: //' | cut -c1-600)"
done
expect_no_log "no desync" host "Out of sync"
inc_gc_done

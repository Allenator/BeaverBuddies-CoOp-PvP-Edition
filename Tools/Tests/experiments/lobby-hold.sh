# BB_EXPECT_DESYNC: this scenario resyncs the copies on purpose
# What keeps the host's lobby game past the game's own retention: the game keeps the scene a load replaced until its
# next load (vanilla-reload-retain), but a host of a saved game keeps its lobby's game through resyncs too. Two arms,
# alternating, BB_REPEAT (6) trials each, the host going through the same three games in both: the lobby's game, the
# game Start loads, and one reload for everyone:
#   lobbyjoin  the guest joins in the lobby, as players do; the reload is a resync (the guest's desync)
#   latejoin   the host starts alone; the reload is the guest joining the game in progress
# An arm may end in -later (every load on the host started a frame later from the scene loader's coroutine,
# BB_LOAD_LATER) or -scrub (the stack below a load's start zeroed first, BB_LOAD_SCRUB), harness switches; or in -tcponly: the host with no WebRTC listener (BB_NO_WEBRTC_LISTENER, a harness switch) and Steam
# networking off, so only its TCP listener runs, the one the guest joins by here
#   alone      no guest at all: the host starts alone, and the reload is its own load of the save from inside the game
#              (loadsave, as the Load game box's Load would without its guard)
#   inplace    no lobby's game: the save hosted in place (hostsave, one load, started as the guest joins), then two
#              resyncs, so the host's first game is the one played, and the third is the second resync's
# So the only difference is whether a guest was connected while the lobby's game was up. The host's games are marked
# as they come (scenes), and 30 s into the third the host says which are alive (retain_check). One TSV row a trial, in
# lobby-trials.tsv in the run's folder; Boehm's statistics on the host (GC_PRINT_STATS) for its in-use heap
unset BB_HITCH_MS
arms=${BB_ARMS:-"lobbyjoin latejoin"}
repeat=${BB_REPEAT:-6}
out="${BB_RUN_DIR:-$BB_TEST_DIR}"
tsv="$out/lobby-trials.tsv"
[ -f "$tsv" ] || printf 'arm\ttrial\tkept\tearlier\talive\tcollected_mb\tinuse_mb\tbb_commit\n' > "$tsv"
bb_commit=$(git -C "$ROOT" rev-parse --short=12 HEAD 2>/dev/null)
settlement="Harness Lobby $(date +%Hh%M%S)"
src=$(copy_save "$settlement" Lobby) || { fail "a saved game to load" "none pinned at BB_BIG_SAVE"; return; }
echo "  the save: $src"
loads() { grep -ac "Load time" "$(bb_log host)"; }
# next_load <from>: waits for the host's next load after that count, then dismisses what it shows and plays 20 s
next_load() {
    local i
    for ((i = 0; i < 300; i++)); do [ "$(loads)" -gt "$1" ] && break; sleep 1; done
    [ "$(loads)" -gt "$1" ] || return 1
    sleep 5; send host dismiss; [ "${base:-}" == alone ] || send client dismiss; sleep 1
    send host "play 2"; sleep 20; send host "play 0"; sleep 2
}
# BB_CENSUS=1: the lobby's game marked with census mark (each of its singletons held weakly, and its event bus as scenes
# marks it), and which of them are alive said in Start's game, where the game's own rule holds the one before, and in
# the third: the same set each time is one way in, kept the same way; sets that differ are kept by chance
lobbymark=scenes
[ -n "${BB_CENSUS:-}" ] && lobbymark="census mark"
census() { [ -n "${BB_CENSUS:-}" ] && echo "  $arm $trial, $1: $(said host census | cut -c1-700)"; return 0; }
kept_total=""
for ((trial = 1; trial <= repeat; trial++)); do
    for arm in $arms; do
        # -cm: the lobby's game marked with census mark (weak references only), not scenes, which collects the heap
        # there; whether that one collection in the lobby is what leaves the stale words
        mark=$lobbymark; case "$arm" in *-cm*) mark="census mark" ;; esac
        # -off: the mod's own taking apart of a replaced game turned off (its FreeReplacedGames setting), the control
        # for what it does; on in every other arm, as players have it
        case "$arm" in *-off*) pref_set ModSetting.beaverbuddies.Settings.FreeReplacedGames 0 ;; *) pref_set ModSetting.beaverbuddies.Settings.FreeReplacedGames 1 ;; esac
        bb_close
        base=${arm%%-*}
        hostlog="$out/gc-$arm-$trial-host.log"
        [ -f "${hostlog:?}" ] && rm -- "$hostlog"
        export BB_GAME_ENV_HOST="GC_PRINT_STATS=1 GC_LOG_FILE=$hostlog"
        # rootscan reads the collector's roots back from its log, which only takes all its output with GC_ONLY_LOG_TO_FILE
        [ -n "${BB_ROOTSCAN:-}" ] && BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST GC_ONLY_LOG_TO_FILE=1"
        # How far threadscan searches from each object (harness settings)
        [ -n "${BB_SCAN_DEPTH:-}" ] && BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_SCAN_DEPTH=$BB_SCAN_DEPTH BB_SCAN_MOST=${BB_SCAN_MOST:-20000}"
        case "$arm" in *-later*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_LOAD_LATER=1" ;; esac
        # -dm, -dm2: the host takes each game apart once it's replaced (BB_DISMANTLE 1; 2 empties big arrays and collections too)
        case "$arm" in *-dm3*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_DISMANTLE=3" ;; *-dm2*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_DISMANTLE=2" ;; *-dm*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_DISMANTLE=1" ;; esac
        # -wd: stackfreeall's words in full (BB_WORD_DETAIL)
        case "$arm" in *-wd*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_WORD_DETAIL=1" ;; esac
        # -rs: the heap address Unity's stack constant reads as, taken by an array of the harness's own before any game loads
        case "$arm" in *-rs*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_RESERVE_HOT=1" ;; esac
        # -nors: the mod reserves nothing at the stray address (BB_NO_STRAY_ADDRESS), as on machines other than Apple Silicon Macs
        case "$arm" in *-nors*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_NO_STRAY_ADDRESS=1" ;; esac
        # -sw: the slot watch on the host (BB_SLOT_WATCH)
        case "$arm" in *-sw*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_SLOT_WATCH=1" ;; esac
        # -often: the host's collector collects after a fortieth of the heap is allocated (GC_FREE_SPACE_DIVISOR), so the
        # game's own allocation sets collections off as it plays
        case "$arm" in *-often*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST GC_FREE_SPACE_DIVISOR=${BB_GC_DIVISOR:-40}" ;; esac
        # -hop: every load from a game on the host (Start, the resync) made through an empty scene (BB_LOAD_HOP)
        case "$arm" in *-hop*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_LOAD_HOP=empty" ;; esac
        case "$arm" in *-scrub*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_LOAD_SCRUB=1" ;; esac
        case "$arm" in
            *-tcponly*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_NO_WEBRTC_LISTENER=1"; pref_set ModSetting.beaverbuddies.Settings.EnableSteamConnection 0 ;;
            *) pref_set ModSetting.beaverbuddies.Settings.EnableSteamConnection 1 ;;
        esac
        bb_launch host || { fail "$arm $trial: the host starts" "no main menu"; continue; }
        if [ "$base" != alone ]; then
            bb_launch client || { fail "$arm $trial: the guest starts" "no main menu"; continue; }
            bb_stack_windows
        fi
        if [ "$base" == inplace ]; then
            # -cw: the load waits for the guest to connect (hostsavewait), so it joins with no game loaded
            case "$arm" in *-cw*) send host "hostsavewait $settlement|Lobby" ;; *) send host "hostsave $settlement|Lobby" ;; esac
            wait_for_watch host "Server started listening" 180 || { fail "$arm $trial: the host hosts the save" "no server"; continue; }
            send client "joinmatch Folktails"
            for ((i = 0; i < 300; i++)); do
                sed -n '/Registering Co-op/,$p' "$(bb_log client)" | grep -aq "Load time" \
                    && [ "$(sed -n '/Registering Co-op/,$p' "$(bb_log host)" | grep -ac "Load time")" -ge 1 ] && break
                sleep 1
            done
            [ $i -lt 300 ] || { fail "$arm $trial: the guest joins" "never loaded"; continue; }
            next_load 0 || true
            said host scenes > /dev/null
            n=$(loads)
            send client "desync traced"
            next_load "$n" || { fail "$arm $trial: the first resync" "the host never loaded again"; continue; }
        elif [ "$base" == lobbyjoin ]; then
            host_saved_game "$settlement" Lobby Folktails "$mark" || { fail "$arm $trial: the guest joins the saved game" "$HOSTED_WHY"; continue; }
            next_load 0 || true
        else
            send host "hostsaveflow $settlement|Lobby"
            for ((i = 0; i < 20; i++)); do grep -aq "Server started listening" "$(bb_log host)" && break; sleep 1; done
            grep -aq "Server started listening" "$(bb_log host)" || send host "click ConfirmButton"
            wait_for_watch host "Server started listening" 180 || { fail "$arm $trial: the host hosts the save" "no server"; continue; }
            wait_for host "Load time" 180 || { fail "$arm $trial: the lobby's load" "never ended"; continue; }
            sleep 3; send host "$mark"; sleep 3
            n=$(loads)
            send host "click ConfirmButton"
            next_load "$n" || { fail "$arm $trial: Start loads the save again" "never did"; continue; }
        fi
        # The game Start loaded, marked; then the reload
        said host scenes > /dev/null
        census "in Start's game"
        n=$(loads)
        # -resync: the reload is the host's own desync, resyncing everyone through the co-op path (a save, then everyone
        # loading it); -loadsave: the host's own load from inside the game, with resyncs off so a guest's report changes nothing
        # -leave: the guest leaves first (the host sees its connection end), then the host's own load from inside the game
        case "$arm" in
            *-leave*)
                g=$(grep -ac "connection ended" "$(bb_log host)")
                send client "exitmenu nosave"
                for ((i = 0; i < 60; i++)); do [ "$(grep -ac "connection ended" "$(bb_log host)")" -gt "$g" ] && break; sleep 1; done
                sleep 3
                send host noresync; send host "loadsave $settlement|Lobby" ;;
            *-resync*) send host desync ;;
            *-loadsave*) send host noresync; send host "loadsave $settlement|Lobby" ;;
            *)
                case "$base" in
                    latejoin) send client "joinmatch Folktails" ;;
                    alone) send host "loadsave $settlement|Lobby" ;;
                    *) send client "desync traced" ;;
                esac ;;
        esac
        next_load "$n" || { fail "$arm $trial: the reload" "the host never loaded again"; continue; }
        sleep 10
        # BB_CLEAN=1: first the check that can't keep a game itself (cleancheck), then the usual one
        [ -n "${BB_CLEAN:-}" ] && echo "  $arm $trial, clean check: $(said host cleancheck | cut -c1-220)"
        retain_check host "$hostlog"
        census "in the third game"
        echo "  $arm $trial: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
        lobby=no; case " $RC_ALIVE " in *" 1 "*) lobby=yes ;; esac
        # BB_STACKSCAN=1: while the lobby's game is alive, the objects the host's main thread's stack points into, and the
        # walk from them alone to it (stackscan): reached from the stack and from no static field or live object (roots),
        # it's held from the stack
        if [ -n "${BB_STACKSCAN:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 3
            r=$(grep -ac "\[Test\] stackscan (\|\[Test\] stackscan: no earlier" "$(bb_log host)")
            send host stackscan
            for ((i = 0; i < ${BB_LEAK_WAIT:-900}; i++)); do
                [ "$(grep -ac "\[Test\] stackscan (\|\[Test\] stackscan: no earlier" "$(bb_log host)")" -gt "$r" ] && break
                sleep 1
            done
            grep -aE "\[Test\] stackscan: [0-9]+ words" "$(bb_log host)" | tail -1 | cut -c1-1500 | sed 's/^/    /'
            grep -aE "\[Test\] stackscan (\(|: no earlier)" "$(bb_log host)" | tail -1 | cut -c1-3000 | sed 's/^/    /'
        fi
        # BB_THREADSCAN=1 (or zero): while the lobby's game is alive, every other thread's stack scanned for words leading to
        # it (threadscan; zero, those words zeroed), and the host checked again after
        if [ -n "${BB_THREADSCAN:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 2
            c=$(grep -ac "\[Test\] threadscan:" "$(bb_log host)")
            [ "$BB_THREADSCAN" == zero ] && send host "threadscan zero" || send host threadscan
            for ((i = 0; i < 600; i++)); do [ "$(grep -ac "\[Test\] threadscan:" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
            grep -a "\[Test\] threadscan:" "$(bb_log host)" | tail -1 | sed -E 's/.*\[Test\] threadscan: //' | cut -c1-2500 | sed 's/^/    threadscan: /'
            sleep 1
            retain_check host "$hostlog"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-threadscan" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
            echo "  $arm $trial, after threadscan: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        fi
        # BB_ROOTSCAN=1 (or zero): while the lobby's game is alive, the collector's static roots scanned for words leading to
        # it (rootscan; zero, those words zeroed), and the host checked again after
        if [ -n "${BB_ROOTSCAN:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 2
            c=$(grep -ac "\[Test\] rootscan:" "$(bb_log host)")
            [ "$BB_ROOTSCAN" == zero ] && send host "rootscan zero" || send host rootscan
            for ((i = 0; i < 600; i++)); do [ "$(grep -ac "\[Test\] rootscan:" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
            grep -a "\[Test\] rootscan:" "$(bb_log host)" | tail -1 | sed -E 's/.*\[Test\] rootscan: //' | cut -c1-2500 | sed 's/^/    rootscan: /'
            sleep 1
            retain_check host "$hostlog"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-rootscan" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
            echo "  $arm $trial, after rootscan: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        fi
        # -zero, -dry: while the lobby's game is alive, for BB_ZERO_FRAMES (300) frames every word on the main thread's
        # stack pointing at a delegate that leads to an earlier game zeroed in the frame it's found (stackzero; -dry only
        # counts them), then full collections in the last of those frames and which earlier games are alive, and the
        # host checked again after. A game that goes when they're zeroed and stays when they're only counted was held by them
        zero=; case "$arm" in *-zero*) zero=" " ;; *-dry*) zero=" dry" ;; esac
        if [ -n "$zero" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 2
            z=$(grep -ac "\[Test\] stackzero:" "$(bb_log host)")
            send host "stackzero ${BB_ZERO_FRAMES:-300}${zero% }"
            for ((i = 0; i < 300; i++)); do [ "$(grep -ac "\[Test\] stackzero:" "$(bb_log host)")" -gt "$z" ] && break; sleep 1; done
            line=$(grep -a "\[Test\] stackzero:" "$(bb_log host)" | tail -1 | sed -E 's/.*\[Test\] stackzero: //')
            echo "    stackzero: ${line:-no answer}" | cut -c1-1200
            zalive=$(echo "$line" | sed -nE 's/.*\[alive: ([0-9 ]*)\].*/\1/p')
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-inframe" "$trial" "" "" "$zalive" "" "" "$bb_commit" >> "$tsv"
            sleep 1
            retain_check host "$hostlog"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-after" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
            echo "  $arm $trial, after: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        fi
        # BB_STACKCLEAR=1: then the words on the stack that lead to it zeroed (stackclear), and the host checked again: a
        # game that goes with them was held by them
        if [ -n "${BB_STACKCLEAR:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 2
            c=$(grep -ac "\[Test\] stackclear:" "$(bb_log host)")
            send host stackclear
            for ((i = 0; i < 300; i++)); do [ "$(grep -ac "\[Test\] stackclear:" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
            grep -a "\[Test\] stackclear:" "$(bb_log host)" | tail -1 | cut -c1-1500 | sed 's/^/    /'
            sleep 1
            retain_check host "$hostlog"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-stackclear" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
            echo "  $arm $trial, after stackclear: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        fi
        # BB_AFTER, while the host's first game is alive, in order (threads, the process's count; pool and finalizer, those
        # threads run deep, then checked; guestleaves, the guest leaves for the main menu (the
        # host's connection with it ends, and its threads), then the host checks again; menu, the host goes back to the
        # main menu (its server closed) and checks there. A game let go then was held from the connection, or the server
        # BB_HEAPTYPES=1: the host's live heap by type after every trial's check, whatever it found (a partial hold, its
        # bus gone and its heap not, included)
        [ -n "${BB_HEAPTYPES:-}" ] && echo "  $arm $trial, heap by type: $(said host heaptypes | cut -c1-2500)"
        # BB_CLEAN=2: after 30 s more of play at speed 2, the clean check again: whether a game kept at the first is
        # kept for good, or only until the threads that worked on it have run on
        if [ "${BB_CLEAN:-}" == 2 ]; then
            send host "play 2"; sleep 30; send host "play 0"; sleep 2
            echo "  $arm $trial, clean check after 30 s of play: $(said host cleancheck | cut -c1-220)"
        fi
        # BB_EACH: harness commands the host answers after every trial's check (logprobe, say)
        for each in ${BB_EACH:-}; do echo "  $arm $trial, $each: $(said host $each | cut -c1-1500)"; done
        after_check() {
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-$1" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
            echo "  $arm $trial, $1: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
        }
        if [ "$lobby" == yes ]; then
            for step in ${BB_AFTER:-}; do
                # An arm ending in -fd has stackfree only find the words (the control), -fz zero them
                [ "$step" == stackfree ] && case "$arm" in *-fd*) step=stackfreedry ;; esac
                [ "$step" == stackfreeall ] && case "$arm" in *-fd*) step=stackfreealldry ;; esac
                [ "$step" == sever ] && case "$arm" in *-sd*) step=severdry ;; esac
                case "$step" in
                    guestleaves)
                        g=$(grep -ac "connection ended" "$(bb_log host)")
                        send client "exitmenu nosave"
                        for ((i = 0; i < 60; i++)); do [ "$(grep -ac "connection ended" "$(bb_log host)")" -gt "$g" ] && break; sleep 1; done
                        sleep 5
                        retain_check host "$hostlog"; after_check guestgone ;;
                    pool|finalizer)
                        # flushpool, flushfinalizer: the pool's threads or the finalizer thread run deep, then checked
                        echo "  $arm $trial: $(said host "flush$step")"
                        retain_check host "$hostlog"; after_check "$step" ;;
                    threads)
                        echo "  $arm $trial: $(said host threads)" ;;
                    heaptypes)
                        echo "  $arm $trial: $(said host heaptypes | cut -c1-2500)" ;;
                    slotdump|stackwords)
                        echo "  $arm $trial, $step: $(said host $step | cut -c1-12000)" ;;
                    ecdump)
                        echo "  $arm $trial: $(said host ecdump | cut -c1-600)" ;;
                    stackfreeall|stackfreealldry)
                        # Every word on every stack and in every register pointing into the first game's own objects
                        # zeroed (stackfreealldry: only counted), once they're worked out, and collected at an update's start
                        send host "play 0"; send host noresync; sleep 2
                        re="\[Test\] stackfreeall( failed)?: ([0-9]+ words|no word|the first game is gone|System)"
                        c=$(grep -acE "$re" "$(bb_log host)")
                        [ "$step" == stackfreealldry ] && send host "stackfreeall dry" || send host stackfreeall
                        for ((i = 0; i < 1200; i++)); do [ "$(grep -acE "$re" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
                        # The last check's lines: its words, and the runtime's roots once the game outlived those
                        grep -a "\[Test\] stackfreeall" "$(bb_log host)" | tail -4 | sed -E 's/.*\[Test\] stackfreeall//' | cut -c1-3000 | sed 's/^/    stackfreeall/'
                        sleep 1
                        retain_check host "$hostlog"; after_check "$step" ;;
                    sever|severdry)
                        # The lobby's game's singletons (BB_CENSUS marks them) each let go of every reference (severdry: only
                        # counted), at an update's start, then collected: how much of the game a stale word still keeps
                        send host "play 0"; send host noresync; sleep 2
                        c=$(grep -acE "\[Test\] sever( failed)?:" "$(bb_log host)")
                        [ "$step" == severdry ] && send host "sever dry" || send host sever
                        for ((i = 0; i < 120; i++)); do [ "$(grep -acE "\[Test\] sever( failed)?:" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
                        grep -aE "\[Test\] sever( failed)?:" "$(bb_log host)" | tail -1 | sed -E 's/.*\[Test\] sever//' | cut -c1-800 | sed 's/^/    sever/'
                        sleep 1
                        retain_check host "$hostlog"; after_check "$step" ;;
                    stackfree|stackfreedry)
                        # Every stack's words leading to the first game zeroed (stackfreedry: only found), and collected at
                        # the next update's start, before any harness command
                        send host "play 0"; send host noresync; sleep 2
                        c=$(grep -acE "\[Test\] stackfree( failed)?:" "$(bb_log host)")
                        [ "$step" == stackfreedry ] && send host "stackfree dry" || send host stackfree
                        for ((i = 0; i < 600; i++)); do [ "$(grep -acE "\[Test\] stackfree( failed)?:" "$(bb_log host)")" -gt "$c" ] && break; sleep 1; done
                        grep -aE "\[Test\] stackfree( failed)?:" "$(bb_log host)" | tail -1 | sed -E 's/.*\[Test\] stackfree//' | cut -c1-1500 | sed 's/^/    stackfree/'
                        sleep 1
                        retain_check host "$hostlog"; after_check "$step" ;;
                    closeserver)
                        # The hosting session ended in place (closeserver), its threads given a few seconds to end
                        said host closeserver > /dev/null
                        sleep 5
                        retain_check host "$hostlog"; after_check closeserver ;;
                    menu)
                        m=$(grep -ac "Registering Main Menu Services" "$(bb_log host)")
                        send host "exitmenu nosave"
                        for ((i = 0; i < 60; i++)); do [ "$(grep -ac "Registering Main Menu Services" "$(bb_log host)")" -gt "$m" ] && break; sleep 1; done
                        sleep 5
                        retain_check host "$hostlog"; after_check menu ;;
                esac
            done
        fi
        # BB_DROP_ORDERS=1: while the lobby's game is alive, EventOrderFix's entries for the earlier games' registries taken
        # out (ordersdrop) and the host checked again: a game that goes with them was kept by that table
        if [ -n "${BB_DROP_ORDERS:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 2
            echo "  $arm $trial: $(said host ordersdrop)"
            sleep 1
            retain_check host "$hostlog"
            echo "  $arm $trial after the drop: the host's ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB, in use ${RC_INUSE:-?} MB"
            printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm-dropped" "$trial" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" "${RC_MB:-}" "${RC_INUSE:-}" "$bb_commit" >> "$tsv"
        fi
        # BB_ROOTS=1: while the lobby's game is alive, the walk from every static field and live object to it (roots, the
        # earliest earlier game). Here, past the game's own hold of the scene just before, a chain it can follow may be
        # what holds it. Paused and with resyncs off: the walk runs type initializers early
        if [ -n "${BB_ROOTS:-}" ] && [ "$lobby" == yes ]; then
            send host "play 0"; send host noresync; sleep 3
            r=$(grep -ac "\[Test\] roots (\|\[Test\] roots: no earlier" "$(bb_log host)")
            send host roots
            for ((i = 0; i < ${BB_LEAK_WAIT:-900}; i++)); do
                [ "$(grep -ac "\[Test\] roots (\|\[Test\] roots: no earlier" "$(bb_log host)")" -gt "$r" ] && break
                sleep 1
            done
            grep -aE "\[Test\] roots: [0-9]+ roots" "$(bb_log host)" | tail -1 | sed 's/^/    /'
            grep -aE "\[Test\] roots (\(|: no earlier)" "$(bb_log host)" | tail -1 | cut -c1-6000 | sed 's/^/    /'
        fi
        kept_total="$kept_total $arm:$lobby"
    done
done
bb_close
unset BB_GAME_ENV_HOST
for arm in $arms; do
    k=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:yes")
    t=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:")
    echo "  $arm: the lobby's game alive after the reload in $k of $t trials"
done
echo "  trials: $tsv"

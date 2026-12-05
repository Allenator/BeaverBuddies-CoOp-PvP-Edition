# Whether the host of a saved game keeps its lobby's game alive once Start has loaded the save again, on each way a host
# plays: double-load-retain's trial in arms, alternating, BB_REPEAT (10) trials each. BB_ARMS ("guest alone"):
#   guest  a guest joined at 127.0.0.1 over TCP, as the scenarios join
#   code   a guest joined by join code over WebRTC with Steam networking off, as players without Steam join
#   alone  nobody joined: the host presses Start alone
# A trial: a fresh host (and guest) on a copy of the pinned big save (BB_BIG_SAVE), hosted with the Load game box's Host
# (loaded for the lobby, marked there with scenes, and again at Start), played at speed 2, checked at each of
# BB_CHECKPOINTS (45 s; the later ones only while a game is kept) with retain_check (lib.sh), and with BB_THIRD=1 back to
# the main menu and loaded a third time, alone. Both copies run with Boehm's own statistics (GC_PRINT_STATS, a log per
# copy and trial in the run's folder). One TSV row a checkpoint, in host-trials.tsv in the run's folder. No profiling
# (BB_HITCH_MS), whose leak finder keeps games itself
unset BB_HITCH_MS
arms=${BB_ARMS:-"guest alone"}
repeat=${BB_REPEAT:-10}
out="${BB_RUN_DIR:-$BB_TEST_DIR}"
tsv="$out/host-trials.tsv"
[ -f "$tsv" ] || printf 'arm\ttrial\tcheckpoint\tkept\tearlier\talive\tcollected_mb\tinuse_mb\tcollections\tguest_collected_mb\tguest_inuse_mb\tdeep\tbb_commit\n' > "$tsv"
bb_commit=$(git -C "$ROOT" rev-parse --short=12 HEAD 2>/dev/null)
settlement="Harness Host $(date +%Hh%M%S)"
src=$(copy_save "$settlement" Retain) || { fail "a saved game to load" "none pinned at BB_BIG_SAVE"; return; }
echo "  the save: $src"
loads() { grep -ac "Load time" "$(bb_log host)"; }
check() {
    local gm="" gi=""
    retain_check host "$hostlog"
    local kept=$RC_KEPT earlier=$RC_EARLIER alive=$RC_ALIVE mb=$RC_MB inuse=$RC_INUSE count=$RC_COUNT line=$RC_LINE
    if [ "$arm" != alone ]; then
        h=$(said client heap)
        gm=$(echo "$h" | sed -nE 's/^collected ([0-9]+) MB.*/\1/p')
        gi=$(gc_inuse "$guestlog" "$(echo "$h" | sed -nE 's/.* ([0-9]+) collections.*/\1/p')")
    fi
    echo "  $arm $trial at $1: host ${line:-no answer}, collected ${mb:-?} MB, in use ${inuse:-?} MB${gm:+; guest collected $gm MB, in use ${gi:-?} MB}"
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm" "$trial" "$1" "${kept:-}" "${earlier:-}" "$alive" "${mb:-}" \
        "${inuse:-}" "${count:-}" "$gm" "$gi" "${BB_DEEP:+1}" "$bb_commit" >> "$tsv"
    RC_KEPT=$kept
}
kept_total=""
for ((trial = 1; trial <= repeat; trial++)); do
    for arm in $arms; do
        first_kept=
        bb_close
        if [ "$arm" == code ]; then
            pref_set ModSetting.beaverbuddies.Settings.EnableSteamConnection 0
            export BB_RTC_CODE=TEST$(LC_ALL=C tr -dc 'A-Z0-9' </dev/urandom | head -c 6)
            export BB_JOIN_ADDRESS="rtc:$BB_RTC_CODE"
        else
            pref_set ModSetting.beaverbuddies.Settings.EnableSteamConnection 1
            unset BB_RTC_CODE BB_JOIN_ADDRESS
        fi
        hostlog="$out/gc-$arm-$trial-host.log"; guestlog="$out/gc-$arm-$trial-guest.log"
        [ -f "${hostlog:?}" ] && rm -- "$hostlog"
        [ -f "${guestlog:?}" ] && rm -- "$guestlog"
        export BB_GAME_ENV_HOST="GC_PRINT_STATS=1 GC_LOG_FILE=$hostlog" BB_GAME_ENV_CLIENT="GC_PRINT_STATS=1 GC_LOG_FILE=$guestlog"
        bb_launch host || { fail "$arm $trial: the host starts" "no main menu"; continue; }
        if [ "$arm" == alone ]; then
            send host "hostsaveflow $settlement|Retain"
            for ((i = 0; i < 20; i++)); do grep -aq "Server started listening" "$(bb_log host)" && break; sleep 1; done
            grep -aq "Server started listening" "$(bb_log host)" || send host "click ConfirmButton"
            wait_for_watch host "Server started listening" 180 || { fail "$arm $trial: the host hosts the save" "no server"; continue; }
            wait_for host "Load time" 180 || { fail "$arm $trial: the lobby's load" "never ended"; continue; }
            sleep 3
            send host scenes
            # The box's Start isn't clickable for its first 1.5 s
            sleep 3
            n=$(loads)
            send host "click ConfirmButton"
            for ((i = 0; i < 300; i++)); do [ "$(loads)" -gt "$n" ] && break; sleep 1; done
            [ "$(loads)" -gt "$n" ] || { fail "$arm $trial: Start loads the save again" "never did"; continue; }
        else
            bb_launch client || { fail "$arm $trial: the guest starts" "no main menu"; continue; }
            bb_stack_windows
            host_saved_game "$settlement" Retain Folktails scenes || { fail "$arm $trial: the guest joins the saved game" "$HOSTED_WHY"; continue; }
        fi
        sleep 3; send host dismiss; [ "$arm" == alone ] || send client dismiss; sleep 1
        played=0
        for at in ${BB_CHECKPOINTS:-45}; do
            send host "play 2"; sleep $((at - played)); send host "play 0"; sleep 2
            played=$at
            check "${at}s"
            [ -n "$first_kept" ] || first_kept=$RC_KEPT
            [ "${RC_KEPT:-0}" -gt 0 ] || break
        done
        if [ -n "${BB_THIRD:-}" ] && [ "${RC_KEPT:-0}" -gt 0 ]; then
            m=$(grep -ac "Registering Main Menu Services" "$(bb_log host)")
            send host "exitmenu nosave"
            for ((i = 0; i < 60; i++)); do [ "$(grep -ac "Registering Main Menu Services" "$(bb_log host)")" -gt "$m" ] && break; sleep 1; done
            sleep 3
            n=$(loads)
            send host "loadsave $settlement|Retain"
            for ((i = 0; i < 200; i++)); do [ "$(loads)" -gt "$n" ] && break; sleep 1; done
            sleep 5; send host dismiss; sleep 1
            send host "speedkey 2"; sleep 30; send host "speedkey 0"; sleep 2
            arm_was=$arm; arm=alone; check third; arm=$arm_was
        fi
        kept_total="$kept_total $arm:${first_kept:-?}"
    done
done
bb_close
unset BB_RTC_CODE BB_JOIN_ADDRESS BB_GAME_ENV_HOST BB_GAME_ENV_CLIENT
for arm in $arms; do
    k=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:[1-9]")
    t=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:")
    echo "  $arm: the lobby's game kept in $k of $t trials"
done
echo "  trials: $tsv"

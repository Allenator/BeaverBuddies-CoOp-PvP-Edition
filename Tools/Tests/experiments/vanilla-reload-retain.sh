# Whether the game itself, with no BeaverBuddies in it, keeps the first game alive once a second load replaces it, beside
# the same with BeaverBuddies and its harness: sp-reload-retain's trial, alternating between the arms of BB_ARMS
# ("vanilla bb"), BB_REPEAT (10) trials each. In the vanilla arm the copy plays from a home of its own whose only mod
# is the probe (Tools/ProbeMod: the harness's loadsave, scenes, heap, speedkey, dismiss and exitmenu, no Harmony and no
# patches), with the Workshop's Harmony and Mod Settings turned off for the run. A trial: a copy of the pinned big save
# (BB_BIG_SAVE) loaded, marked (scenes; BB_NO_MARK=1 leaves the first game unmarked and forces no collection in it),
# loaded again from inside the game, played 45 s at speed 2, then scenes and heap. Every copy runs with Boehm's own
# statistics (GC_PRINT_STATS, a log per trial in the run's folder), whose "In-use heap" after the check's collection is
# the live heap as the collector itself marked it, a second reading beside scenes. One TSV row a trial, in
# retain-trials.tsv in the run's folder
# An arm is vanilla or bb, and may end in -nomark (nothing done in the first game: kept or not told by the collector's
# in-use heap alone, past BB_KEPT_MB, 2700 on the pinned save, where one game is about 1.9 GB and two 3.4) or -initstacks
# (MONO_DEBUG=init-stacks: the runtime fills each method's stack frame as it's entered, so a frame holds no stale words
# from before; a game kept by such a word on a managed stack would be kept less)
arms=${BB_ARMS:-"vanilla bb"}
repeat=${BB_REPEAT:-10}
out="${BB_RUN_DIR:-$BB_TEST_DIR}"
tsv="$out/retain-trials.tsv"
[ -f "$tsv" ] || printf 'arm\ttrial\tcheckpoint\tkept\tearlier\talive\tcollected_mb\tinuse_mb\tkept_by_heap\tcollections\tmarked\tdeep\tbb_commit\n' > "$tsv"
bb_commit=$(git -C "$ROOT" rev-parse --short=12 HEAD 2>/dev/null)
# The players' own homes, as lib.sh set them, to put back as this ends
home_bb=$BB_HOME; saves_bb=$BB_SAVES; own_bb=$BB_OWN_MODS
home_vanilla="$HOME/Library/Caches/TimberbornHomes/Vanilla"
use_home() {
    if [ "$1" == vanilla ]; then
        export BB_HOME=$home_vanilla BB_SAVES="$home_vanilla/Documents/Timberborn/Saves"
        # None of the player's mods linked in, and only the probe on
        BB_OWN_MODS="BeaverBuddies GameModes TimberEmpires BBProbe"
    else
        export BB_HOME=$home_bb BB_SAVES=$saves_bb
        BB_OWN_MODS=$own_bb
    fi
}
# The vanilla home laid out, the probe built into it, and its save
use_home vanilla
bb_home_prepare
for m in "$BB_HOME/Documents/Timberborn/Mods"/*; do
    [ -L "$m" ] && { fail "the vanilla home has no other mods" "$m is linked in"; use_home bb; return; }
done
(cd "$ROOT/Tools/ProbeMod" && dotnet build -c Release -nologo -v q -p:DocumentsPath="$BB_HOME/Documents/" -p:InstallProbe=true 2>&1 | tail -2) | sed 's/^/  /'
[ -f "$BB_HOME/Documents/Timberborn/Mods/BBProbe/version-1.1/BBProbe.dll" ] || { fail "the probe is built" "no BBProbe.dll"; use_home bb; return; }
settlement="Harness Vanilla $(date +%Hh%M%S)"
src=$(copy_save "$settlement" Retain) || { fail "a saved game to load" "none pinned at BB_BIG_SAVE"; use_home bb; return; }
use_home bb
copy_save "$settlement" Retain > /dev/null
echo "  the save: $src"
# Which mods play: the Workshop's Harmony and Mod Settings off for the run (BeaverBuddies needs them: back on for its
# arm), the probe on
mods_for() {
    if [ "$1" == vanilla ]; then
        pref_set "ModEnabled.Steam Workshop.3284904751.Harmony" 0
        pref_set "ModEnabled.Steam Workshop.3283831040.eMka.ModSettings" 0
        pref_set "ModEnabled.Local.BBProbe.bbprobe" 1
    else
        pref_set "ModEnabled.Steam Workshop.3284904751.Harmony" 1
        pref_set "ModEnabled.Steam Workshop.3283831040.eMka.ModSettings" 1
    fi
}
loads() { grep -ac "Load time" "$(bb_log host)"; }
# to_menu: back to the main menu without the exit save, waited for
to_menu() {
    local m i
    m=$(grep -aEc "$ready" "$(bb_log host)")
    send host "exitmenu nosave"
    for ((i = 0; i < 60; i++)); do [ "$(grep -aEc "$ready" "$(bb_log host)")" -gt "$m" ] && break; sleep 1; done
    sleep 3
}
# check <checkpoint>: retain_check on the host (lib.sh), a row of the TSV, and kept set to how many earlier games are alive
check() {
    retain_check host "$gclog"
    kept=$RC_KEPT
    heap_kept=
    [ -n "$RC_INUSE" ] && { [ "$RC_INUSE" -gt "${BB_KEPT_MB:-2700}" ] && heap_kept=1 || heap_kept=0; }
    echo "  $arm $trial at $1: ${RC_LINE:-no answer}; collected ${RC_MB:-?} MB; the collector's in-use heap ${RC_INUSE:-?} MB"
    printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$arm" "$trial" "$1" "${RC_KEPT:-}" "${RC_EARLIER:-}" "$RC_ALIVE" \
        "${RC_MB:-}" "${RC_INUSE:-}" "$heap_kept" "${RC_COUNT:-}" "$marked" "${BB_DEEP:+1}" "$bb_commit" >> "$tsv"
}
kept_total=""
first_kept=
for ((trial = 1; trial <= repeat; trial++)); do
    for arm in $arms; do
        first_kept=; first_heap=
        base=${arm%%-*}
        use_home "$base"
        mods_for "$base"
        bb_close
        gclog="$out/gc-$arm-$trial.log"
        [ -f "${gclog:?}" ] && rm -- "$gclog"
        export BB_GAME_ENV_HOST="GC_PRINT_STATS=1 GC_LOG_FILE=$gclog"
        case "$arm" in *-initstacks*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST MONO_DEBUG=init-stacks" ;; esac
        # -interior: the collector takes a word pointing anywhere inside an object for a pointer to it, so more stale words
        # on a stack hold what they point into
        case "$arm" in *-interior*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST GC_ALL_INTERIOR_POINTERS=1" ;; esac
        # -often: the collector collects after a fortieth of the heap is allocated (GC_FREE_SPACE_DIVISOR, BB_GC_DIVISOR),
        # not a third, so the game's own allocation sets collections off as it plays, from its own code: whether those keep
        # the game before as the load's and the checks' collections do
        case "$arm" in *-often*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST GC_FREE_SPACE_DIVISOR=${BB_GC_DIVISOR:-40}" ;; esac
        # -hop: every load from a game made through an empty scene (BB_LOAD_HOP, a harness switch; BeaverBuddies only)
        case "$arm" in *-hop*) BB_GAME_ENV_HOST="$BB_GAME_ENV_HOST BB_LOAD_HOP=empty" ;; esac
        if [ "$base" == vanilla ]; then ready="\[Test\] probe ready"; else ready="Registering Main Menu Services"; bb_mod_flags; fi
        # -x86: the copy plays as an Intel Mac's does, under Rosetta
        case "$arm" in *-x86*) export BB_ARCH_HOST=x86_64 ;; *) unset BB_ARCH_HOST ;; esac
        bb_open host
        wait_for_watch host "$ready" 120 || { fail "$arm $trial: the copy starts" "no main menu"; continue; }
        if [ "$trial" == 1 ]; then
            echo "  $arm: $(sed -n '/^Modded:/,/^[^-]/p' "$(bb_log host)" | grep -a '^- ' | tr '\n' ' ')"
        fi
        sleep 2
        # -stackfill: no loads, only whether init-stacks takes effect in this copy (the probe's stackfill), at the main menu
        case "$arm" in *-stackfill*) echo "  $arm $trial: $(said host stackfill)"; continue ;; esac
        send host "loadsave $settlement|Retain"
        for ((i = 0; i < 20; i++)); do grep -aq "Loading saved game" "$(bb_log host)" && break; sleep 1; done
        grep -aq "Loading saved game" "$(bb_log host)" || send host "click ConfirmButton"
        wait_for_watch host "Load time" 180 || { fail "$arm $trial: the first load" "never ended"; continue; }
        sleep 5; send host dismiss; sleep 1
        marked=1
        case "$arm" in *-nomark*) nomark=1 ;; *) nomark=${BB_NO_MARK:-} ;; esac
        if [ -n "$nomark" ]; then marked=0; else send host scenes; sleep 2; fi
        # -viamenu: the second load from the main menu, the first game left for it first
        case "$arm" in *-viamenu*) to_menu ;; esac
        # -later: the second load started a frame later from a coroutine on the scene loader's behaviour, as a resync's
        # is (the harness's loadsave ...|later; BeaverBuddies only)
        later=; case "$arm" in *-later*) later="|later" ;; esac
        # -steps<letters> (vanilla): the second load after some of the empty-scene hop's steps (the probe's loadsave
        # ...|hop:<letters>: u scene unloaded into an empty one, a unused assets unloaded, g collected, f a frame only)
        case "$arm" in *-steps*) later="|hop:${arm##*-steps}" ;; esac
        n=$(loads)
        send host "loadsave $settlement|Retain$later"
        for ((i = 0; i < 200; i++)); do [ "$(loads)" -gt "$n" ] && break; sleep 1; done
        [ "$(loads)" -gt "$n" ] || { fail "$arm $trial: the second load" "never ended"; continue; }
        sleep 5; send host dismiss; sleep 1
        # BB_CHECKPOINTS: the seconds of play at which to check (45), the later ones only while a game is kept, to see whether
        # it's let go as the game plays on. Then, while one is kept, a third game: -thirdmenu (or BB_THIRD=1) back to the main
        # menu, checked there, and the save loaded from it; -thirdgame loaded again from inside the game. Each checked in it
        # after 30 s, scenes numbering the games so it says which one is kept
        played=0
        for at in ${BB_CHECKPOINTS:-45}; do
            send host "speedkey 2"; sleep $((at - played)); send host "speedkey 0"; sleep 2
            played=$at
            check "${at}s"
            [ -n "$first_kept" ] || { first_kept=$kept; first_heap=$heap_kept; }
            [ "${kept:-0}" -gt 0 ] || [ "$heap_kept" == 1 ] || break
        done
        # -unload: while one is kept, Unity's unloading of unused assets and full collections, from a frame of their own
        # (unloadassets), as each scene load does once its scene is in, and checked again
        case "$arm" in *-unload*)
            if [ "${kept:-0}" -gt 0 ] || [ "$heap_kept" == 1 ]; then
                u=$(grep -ac "\[Test\] unloadassets: done" "$(bb_log host)")
                send host unloadassets
                for ((i = 0; i < 120; i++)); do [ "$(grep -ac "\[Test\] unloadassets: done" "$(bb_log host)")" -gt "$u" ] && break; sleep 0.5; done
                check unloaded
            fi ;;
        esac
        # -flush: while one is kept, the thread pool's threads and then the finalizer thread run deep (flushpool,
        # flushfinalizer), each checked after: a game kept by a stale word on an idle managed thread's stack goes with it
        case "$arm" in *-flush*)
            if [ "${kept:-0}" -gt 0 ] || [ "$heap_kept" == 1 ]; then
                echo "  $arm $trial: $(said host flushpool)"
                check pool
            fi
            if [ "${kept:-0}" -gt 0 ] || [ "$heap_kept" == 1 ]; then
                echo "  $arm $trial: $(said host flushfinalizer)"
                check finalizer
            fi ;;
        esac
        third=
        case "$arm" in *-thirdmenu*) third=menu ;; *-thirdgame*) third=game ;; *) [ -n "${BB_THIRD:-}" ] && third=menu ;; esac
        if [ -n "$third" ] && { [ "${kept:-0}" -gt 0 ] || [ "$heap_kept" == 1 ]; }; then
            if [ "$third" == menu ]; then to_menu; check menu; fi
            n=$(loads)
            send host "loadsave $settlement|Retain"
            for ((i = 0; i < 200; i++)); do [ "$(loads)" -gt "$n" ] && break; sleep 1; done
            sleep 5; send host dismiss; sleep 1
            send host "speedkey 2"; sleep 30; send host "speedkey 0"; sleep 2
            check third
        fi
        kept_total="$kept_total $arm:${first_kept:-?}:${first_heap:-?}"
    done
done
bb_close
for arm in $arms; do
    k=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:[1-9]")
    kh=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:[^:]*:1$")
    t=$(echo "$kept_total" | tr ' ' '\n' | grep -c "^$arm:")
    echo "  $arm: the first game kept in $k of $t trials by scenes, $kh by the collector's in-use heap"
done
echo "  trials: $tsv"
[ -d "$home_vanilla/Documents/Timberborn/Saves/$settlement" ] && mv "$home_vanilla/Documents/Timberborn/Saves/$settlement" "$out/vanilla-save-$(date +%s)"
use_home bb
unset BB_GAME_ENV_HOST BB_ARCH_HOST

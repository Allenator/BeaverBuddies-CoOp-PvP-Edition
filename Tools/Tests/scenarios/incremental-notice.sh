# The main menu's tip about the launch option that shortens the game's freezes (Help.IncrementalNotice): shown while
# incremental garbage collection is off, not shown again once the player says so, and never with the option in use
# (BB_GAME_ARGS hands the copy the launch option, as Steam's launch options would)
pref_set ModSetting.beaverbuddies.Settings.ShowIncrementalNotice 1
bb_close
bb_launch host || { fail "the copy starts" "no main menu"; return; }
sleep 2
expect_log "the game says incremental collection is off, and how to turn it on" host "Incremental garbage collection is off \(the launch option -gc-max-time-slice 3 turns it on\)"
expect_log "the tip is shown" host "Showing the tip about the launch option"
send host "click InfoButton"; sleep 1
expect_log "its last button stops it" host "The tip about the launch option won't be shown again"
bb_close
bb_launch host || { fail "the copy starts again" "no main menu"; return; }
sleep 2
[ "$(grep -ac "Showing the tip about the launch option" "$(bb_log host)")" -eq 0 ] && pass "not shown again" || fail "not shown again" "the tip came up after it was turned off"
bb_close
pref_set ModSetting.beaverbuddies.Settings.ShowIncrementalNotice 1
BB_GAME_ARGS="-gc-max-time-slice 3" bb_launch host || { fail "the copy starts with the launch option" "no main menu"; return; }
sleep 2
expect_log "with the launch option, incremental collection is on" host "Incremental garbage collection is on"
[ "$(grep -ac "Showing the tip about the launch option" "$(bb_log host)")" -eq 0 ] && pass "and no tip is shown" || fail "and no tip is shown" "the tip came up with incremental collection on"
expect_no_errors "no errors"
bb_close

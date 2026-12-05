# A measurement, not a check: whether incremental garbage collection can be turned on without touching the game's
# boot.config. One copy launched with BB_GAME_ARGS (launch arguments, as Steam's launch options give them) and
# BB_GAME_ENV (its environment), and what the game says of its collector at the main menu
bb_close
bb_launch host || { fail "the copy starts" "no main menu, with arguments '${BB_GAME_ARGS:-}' and environment '${BB_GAME_ENV:-}'"; return; }
sleep 3
echo "  arguments '${BB_GAME_ARGS:-}', environment '${BB_GAME_ENV:-}': $(said host heap)"
pass "the copy reaches the main menu"
bb_close

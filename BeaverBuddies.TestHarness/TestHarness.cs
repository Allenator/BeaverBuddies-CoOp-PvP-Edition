using BeaverBuddies.Connect;
using BeaverBuddies.Events;
using BeaverBuddies.Matchmaking;
using BeaverBuddies.MultiStart;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Timberborn.BlockSystem;
using Timberborn.Buildings;
using Timberborn.Coordinates;
using Timberborn.CoreUI;
using Timberborn.GameSceneLoading;
using Timberborn.MapRepositorySystem;
using Timberborn.NewGameConfigurationSystem;
using Timberborn.SingletonSystem;
using UnityEngine;

namespace BeaverBuddies.DevTools
{
    /**
     * A debug helper for playing a multiplayer game against yourself: two
     * copies of the game on one machine, each started with BB_INSTANCE set
     * to its own name, which also gives each its own player ID. Each reads
     * its commands from ~/Library/Caches/BeaverBuddies-test-<name> (out of
     * iCloud, which brings deleted files back),
     * one per line, and deletes the file once it ran them.
     *
     * At the main menu: "hostmatch Map Faction" starts a new game as a
     * match's host would (mixed factions, each player places their own
     * start) and hosts it; "joinmatch Faction [address]" joins it as the
     * match's other player, at 127.0.0.1 by default. "hostnew Map Faction"
     * hosts a new game as the New Game screens' Host game button does. A
     * map is a built-in one's name, or user:Name for one in the Maps folder.
     * In game, through the same events a player's clicks make:
     * "place Template x y z [0|90|180|270] [instant]", "delete x y z", "speed n", "check x y z" logs what's there and whether it's finished;
     * "build Template x y z [0|90|180|270]" places it through the game's own
     * placer, as the building tool does, so whatever hooks a click sees it;
     * "center" logs the tile in the middle of the screen;
     * Alone too, for what doesn't need another player: "newgame Map Faction [mode]"
     * at the main menu; in game "buildnow Template x y z [0|90|180|270]"
     * places it finished, "infect x y z" infects the workers of the
     * workplace there with badwater, "workers x y z" logs who works there,
     * "speedsolo n" sets the speed, "detonate x y z" lights the dynamite there, "look x y z [zoom]" points the camera there,
     * "lever x y z spring|press|release|hold n|http on" works the lever there as its panel or the HTTP API does,
     * "leverwatch x y z ticks label" logs it tick by tick (see LeverWatch),
     * "send x y z tx ty tz" orders the troops of the building at x y z to the
     * tile tx ty tz (in a multiplayer game).
     * "until [speed n] [ticks t] [te-probe words :: regex]" sets the game
     * going at that speed, asks Timber Empires' probe every frame and pauses
     * the game as soon as its answer matches (logging "until matched:
     * answer"), or t ticks on ("until timed out: last answer" when there's a
     * probe that never matched); "until off" drops the watch (logging "until
     * stopped: last answer").
     * And anywhere, "dismiss" presses OK on the dialogs showing.
     * Does nothing unless BB_INSTANCE is set. It's in a DLL of its own,
     * BeaverBuddies.TestHarness, which only a test run installs beside
     * BeaverBuddies' (see HarnessStarter).
     */
    public class TestHarness : IUpdatableSingleton, IUnloadableSingleton
    {
        public static readonly string Instance = Environment.GetEnvironmentVariable("BB_INSTANCE");
        public static bool Active => !string.IsNullOrEmpty(Instance);

        private static string Flag => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Library", "Caches", "BeaverBuddies-test-" + Instance);

        private readonly GameModeSpecService _gameModeSpecService;
        private readonly GameSceneLoader _gameSceneLoader;
        private readonly ClientConnectionService _clientConnectionService;
        private readonly PanelStack _panelStack;
        private readonly VisualElementLoader _visualElementLoader;
        private readonly Bindito.Core.IContainer _container;
        private float _nextPoll;
        private Timberborn.BlockObjectTools.PreviewPlacer _previewPlacer;

        public TestHarness(GameModeSpecService gameModeSpecService, GameSceneLoader gameSceneLoader, ClientConnectionService clientConnectionService, PanelStack panelStack,
            VisualElementLoader visualElementLoader, Bindito.Core.IContainer container)
        {
            _container = container;
            SlotWatch.Start();
            ReserveHotAddress();
            _visualElementLoader = visualElementLoader;
            _panelStack = panelStack;
            _gameModeSpecService = gameModeSpecService;
            _gameSceneLoader = gameSceneLoader;
            _clientConnectionService = clientConnectionService;
        }

        // The commands read and not yet run, in order, kept across scenes: a click waits at their head (see Waits)
        private static readonly List<string> Commands = new List<string>();
        private static float _waitingSince = -1;

        // A click on a button a player couldn't click yet, one not there, shown or laid out, or under something else,
        // waits for it, as the player would for the menu to come up, 5 s at most; then it's run and fails saying why
        private bool Waits(string[] words)
        {
            if (words[0] != "click" || words.Length < 2) return false;
            if (_waitingSince < 0) _waitingSince = Time.unscaledTime;
            if (Time.unscaledTime - _waitingSince > 5) return false;
            try
            {
                var button = FindButton(words);
                return button == null || Unclickable(button) != null;
            }
            catch (Exception)
            {
                // No panel up yet
                return true;
            }
        }

        // click name [n]: the nth of the buttons by that name on the panel on top, the first by default
        private UnityEngine.UIElements.Button FindButton(string[] a)
        {
            // With no panel open, the entity panel and the rest of the screen: the shown buttons of every UI document
            if (_panelStack._stack.Count == 0)
                return UnityEngine.Object.FindObjectsOfType<UnityEngine.UIElements.UIDocument>().Select(d => d.rootVisualElement).Where(r => r != null)
                    .SelectMany(r => UnityEngine.UIElements.UQueryExtensions.Query<UnityEngine.UIElements.Button>(r, a[1]).ToList())
                    .Where(b => b.resolvedStyle.display != UnityEngine.UIElements.DisplayStyle.None && b.panel != null)
                    .ElementAtOrDefault(a.Length > 2 ? I(a[2]) : 0);
            var panel = _panelStack._stack.Peek().PanelController.GetPanel();
            return UnityEngine.UIElements.UQueryExtensions.Query<UnityEngine.UIElements.Button>(panel, a[1]).ToList().ElementAtOrDefault(a.Length > 2 ? I(a[2]) : 0);
        }

        // The harness of the game being played, for what runs between games (chaos mode)
        internal static TestHarness Current { get; private set; }

        // Held past its scene, it would keep the whole game it was in, and skew what tests measure
        public void Unload()
        {
            if (Current == this) Current = null;
        }

        // The address of a local of this update's own frame: stackfree scans the main thread's stack from here up, the
        // game's and Unity's frames, not the frames of the harness command running below it
        private static long _updateFrame;

        public unsafe void UpdateSingleton()
        {
            long here = 0;
            _updateFrame = (long)&here;
            Current = this;
            // stackfree's work, here before any harness command runs, so no frame of the harness's own is on the stack as
            // the heap is collected
            if (_allOwn != null)
            {
                try { Plugin.Log($"[Test] stackfreeall: {FreeAllFromStacks()}"); }
                catch (Exception e) { Plugin.Log($"[Test] stackfreeall failed: {e.ToString().Replace('\n', ' ')}"); }
            }
            if (_cleanPending)
            {
                _cleanPending = false;
                try { Plugin.Log($"[Test] cleancheck: {CleanCheck()}"); }
                catch (Exception e) { Plugin.Log($"[Test] cleancheck: failed: {e.Message}"); }
                ScrubBelow(64);
            }
            if (_severPending)
            {
                _severPending = false;
                try { Plugin.Log($"[Test] sever: {Sever()}"); }
                catch (Exception e) { Plugin.Log($"[Test] sever failed: {e.ToString().Replace('\n', ' ')}"); }
            }
            if (_freePending)
            {
                _freePending = false;
                try { Plugin.Log($"[Test] stackfree: {FreeFromStacks()}"); }
                catch (Exception e) { Plugin.Log($"[Test] stackfree failed: {e.ToString().Replace('\n', ' ')}"); }
            }
            if (Active && _zeroFrames > 0) ZeroStep();
            DismantleStep();
            LoadWhenJoined();
            if (Active) Chaos.Update();
            if (Active) LeverWatch.Update();
            if (!Active) return;
            if (_untilProbe != null || _untilTick >= 0) CheckUntil();
            if (Time.unscaledTime < _nextPoll) return;
            _nextPoll = Time.unscaledTime + 0.05f;
            if (File.Exists(Flag))
            {
                Commands.AddRange(File.ReadAllLines(Flag));
                File.Delete(Flag);
            }
            while (Commands.Count > 0)
            {
                string line = Commands[0];
                string[] words = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && Waits(words)) return;
                Commands.RemoveAt(0);
                _waitingSince = -1;
                if (words.Length == 0) continue;
                Plugin.Log($"[Test] {line}");
                try
                {
                    Run(words);
                }
                catch (Exception e)
                {
                    Plugin.LogError($"[Test] {line} failed: {e}");
                }
            }
        }

#if IS_STEAM
        // The made-up hosts of "mockmatches": one for every way a match can read
        private List<Matchmaking.OpenMatch> MockMatches()
        {
            string normal = _gameModeSpecService?.GetDefaultSpec().DisplayNameLocKey;
            var mine = Matchmaking.MatchMods.Local;
            Matchmaking.MatchMods.Entry Mod(string id, string name, string version) => new() { id = id, name = name, version = version };
            List<Matchmaking.MatchMods.Entry> Mods(Func<List<Matchmaking.MatchMods.Entry>, IEnumerable<Matchmaking.MatchMods.Entry>> change) =>
                change(mine.Select(m => new Matchmaking.MatchMods.Entry { id = m.id, name = m.name, version = m.version, workshop = m.workshop }).ToList()).ToList();
            var gameModes = GameModes.Modes.For(alone: false);
            string Option(int index) => gameModes.Count == 0 ? null : gameModes[Math.Min(index, gameModes.Count - 1)].Id;
            var changed = GameModes.GameSettings.All.OfType<GameModes.ChoiceSetting>().Where(g => g.Values.Count > 1).Take(3)
                .ToDictionary(g => g.Id, g => g.Values.First(v => v != g.Default));
            Matchmaking.MatchPicks Picks(string name, string map, int option, Dictionary<string, string> settings = null, int players = 0) => new()
            {
                name = name, mapTitle = map, faction = "Folktails", modeLocKey = normal,
                options = Option(option) == null ? new() : new() { [Matchmaking.MatchOptions.GameModeId] = Option(option) },
                settings = settings ?? new(),
                mode = players > 0 ? new() { [nameof(MultiStart.MultiplayerNewGameModeSpec.Players)] = players } : new(),
            };
            string game = Timberborn.Versioning.GameVersions.CurrentVersion.ToString();
            string protocol = Matchmaking.MatchKeys.ProtocolVersion.ToString();
            Matchmaking.OpenMatch Match(Matchmaking.MatchPicks picks, string platform, bool hosted, int players, List<Matchmaking.MatchMods.Entry> mods = null,
                bool compatible = true, bool otherMods = false, string gameVersion = null, string protocolVersion = "same") => new()
            {
                lobby = (ulong)(picks.name.GetHashCode() & 0x7fffffff), joinCode = hosted ? "MOCK" + picks.name.Length : null, platform = platform,
                picks = picks, hosted = hosted, players = players, maxPlayers = Matchmaking.MatchList.MaxPlayers(picks),
                mods = mods ?? Mods(m => m), otherMods = otherMods, compatible = compatible,
                game = gameVersion ?? game, protocol = protocolVersion == "same" ? protocol : protocolVersion, debug = Settings.Debug ? "1" : "0",
            };
            string bb = mine.FirstOrDefault(m => m.id == Plugin.ID)?.version ?? "1.1.0-1.5.4";
            return new List<Matchmaking.OpenMatch>
            {
                // Joinable: a full-ish multi-start game, and a co-op one with no cap
                Match(Picks("Ana", "Waterfalls", 1, players: 4), "steam", true, 2),
                Match(Picks("Bjorn", "Lakes", 0, changed), "epic", true, 3),
                // A Quick match with other mods: a Steam player gets them first
                Match(Picks("Chiara", "Meander", 1), "steam", false, 1, Mods(m => m.Append(Mod("Ladders", "Ladders", "2.0.1"))), otherMods: true),
                // Can't join: other mods in a hosted game
                Match(Picks("Dmitri", "Waterfalls", 0), "epic", true, 1,
                    Mods(m => m.Where(e => e.id != Plugin.ID).Take(1).Select(e => Mod(e.id, e.name, e.version + "-old"))
                        .Concat(new[] { Mod(Plugin.ID, "BeaverBuddies", bb), Mod("Ladders", "Ladders", "2.0.1"), Mod("BetterBeavers", "Better Beavers", "0.9.3") })),
                    compatible: false, otherMods: true),
                // Can't join: an older BeaverBuddies
                Match(Picks("Emil", "Lakes", 1, players: 2), "steam", true, 1, Mods(m => m.Select(e => e.id == Plugin.ID ? Mod(e.id, e.name, "1.1.0-1.4.9") : e)),
                    compatible: false, otherMods: true, protocolVersion: "5"),
                // Can't join: another version of Timberborn
                Match(Picks("Fatima", "Meander", 0), "epic", false, 1, gameVersion: "1.0.12.4", compatible: false),
                // Can't join: a BeaverBuddies too old to say why
                Match(Picks("Gus", "Waterfalls", 0), "other", true, 1, mods: null, compatible: false, protocolVersion: null),
                // Can't join: the same mods, but a different build
                Match(Picks("Hana with a rather long name for a beaver", "Lakes", 1), "steam", true, 1, compatible: false, otherMods: true),
            };
        }
#endif

        private static int I(string s) => int.Parse(s, CultureInfo.InvariantCulture);

        // A built-in map by name, or one of the player's own as user:Name
        private static MapFileReference Map(string name) =>
            name.StartsWith("user:") ? MapFileReference.FromUserFolder(name.Substring(5)) : MapFileReference.FromResource(name);

        // Why a player couldn't click the element, or null if they could: it's hidden, not laid out yet, or something
        // else is on top at its middle, where a click on it would land
        private static string Unclickable(UnityEngine.UIElements.VisualElement element)
        {
            for (var e = element; e != null; e = e.parent)
            {
                if (e.resolvedStyle.display == UnityEngine.UIElements.DisplayStyle.None) return $"hidden (#{e.name} isn't displayed)";
                if (e.resolvedStyle.visibility == UnityEngine.UIElements.Visibility.Hidden) return $"hidden (#{e.name} is invisible)";
            }
            var bounds = element.worldBound;
            if (float.IsNaN(bounds.width) || bounds.width <= 0 || bounds.height <= 0) return "not laid out yet";
            var top = element.panel?.Pick(bounds.center);
            if (top == null) return "nothing takes a click at its middle";
            if (top != element && !element.Contains(top)) return $"under #{top.name} .{string.Join(".", top.GetClasses())}";
            return null;
        }


        // The game's difficulty the next hostmatch plays on ("difficulty Hard"), the usual one otherwise
        private string _difficulty;
        private Timberborn.NewGameConfigurationSystem.GameModeSpec PickedMode(GameModeSpecService modes) =>
            _difficulty == null ? modes.GetDefaultSpec()
                : modes.GetSpecsOrdered().First(m => m.DisplayNameLocKey.EndsWith("." + _difficulty));

        // The watch "until" set: a probe and what its answer should match, or the tick to pause at
        private string[] _untilProbe;
        private Regex _untilMatch;
        private string _untilLast = "";
        private int _untilTick = -1;

        private void SetUntil(string[] a)
        {
            _untilProbe = null;
            _untilTick = -1;
            if (a.Length > 1 && a[1] == "off")
            {
                Plugin.Log($"[Test] until stopped: {_untilLast}");
                return;
            }
            _untilLast = "";
            int from = 1;
            float? speed = null;
            if (a.Length > from + 1 && a[from] == "speed")
            {
                speed = float.Parse(a[from + 1], CultureInfo.InvariantCulture);
                from += 2;
            }
            if (a.Length > from + 1 && a[from] == "ticks")
            {
                _untilTick = Replay.TicksSinceLoad + I(a[from + 1]);
                from += 2;
            }
            if (from < a.Length)
            {
                int split = Array.IndexOf(a, "::");
                if (split <= from || split == a.Length - 1) throw new Exception("until [speed n] [ticks t] [te-probe words :: regex]");
                _untilMatch = new Regex(string.Join(" ", a.Skip(split + 1)));
                _untilProbe = a.Skip(from).Take(split - from).ToArray();
            }
            // Set going here, after the watch, so a pause it makes at once comes after
            if (speed != null) Record(new SpeedSetEvent() { speed = speed.Value });
        }

        // Every frame while a watch is set: paused on every machine once it's met, or its ticks are up
        private void CheckUntil()
        {
            string result = null;
            if (_untilProbe != null)
            {
                try
                {
                    _untilLast = Probe(_untilProbe);
                }
                catch (Exception e)
                {
                    _untilLast = $"failed: {(e.InnerException ?? e).Message}";
                }
                if (_untilMatch.IsMatch(_untilLast)) result = "matched";
            }
            if (result == null && _untilTick >= 0 && Replay.TicksSinceLoad >= _untilTick)
            {
                // Only ticks to wait for, they're what was wanted
                if (_untilProbe == null) _untilLast = $"tick {Replay.TicksSinceLoad}";
                result = _untilProbe == null ? "matched" : "timed out";
            }
            if (result == null) return;
            _untilProbe = null;
            _untilTick = -1;
            Record(new SpeedSetEvent() { speed = 0 });
            Plugin.Log($"[Test] until {result}: {_untilLast}");
        }

        // What Timber Empires' harness probe (its DevTools/HarnessProbe) answers on this copy
        private static string Probe(string[] args)
        {
            Type probe = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("TimberEmpires.DevTools.HarnessProbe")).FirstOrDefault(t => t != null)
                ?? throw new Exception("Timber Empires isn't loaded");
            return Convert.ToString(probe.GetMethod("Run").Invoke(null, new object[] { args }), CultureInfo.InvariantCulture);
        }

        internal void Run(string[] a)
        {
            switch (a[0])
            {
                case "difficulty":
                    _difficulty = a[1];
                    break;
                case "hostmatch":
                {
                    var modes = _gameModeSpecService ?? throw new Exception("not at the main menu");
                    string map = a[1], faction = a[2];
                    HarnessFlags.HostsMatch = true;
                    MatchHooks.RaiseStarting(faction, true, true);
                    var mode = new MultiplayerNewGameModeSpec(PickedMode(modes), 2);
                    string settlement = "Test " + DateTime.Now.ToString("yyyy-MM-dd HH'h'mm", CultureInfo.InvariantCulture);
                    NewGameHosting.Pending = true;
                    // hostmatch Map Faction [game mode id], as the Game mode dropdown would pick it
                    Matchmaking.MatchOptions.StartGameWith(a.Length > 3 && a[3] != ""
                        ? new System.Collections.Generic.Dictionary<string, string> { [Matchmaking.MatchOptions.GameModeId] = a[3] }
                        : Matchmaking.MatchOptions.Current());
                    _gameSceneLoader.StartNewGame(
                        new NewGameConfiguration(faction, Map(map), mode, settlement));
                    break;
                }
                case "hostnew":
                {
                    // hostnew Map Faction [game mode id]: what the New Game screens' Host game button does
                    var modes = _gameModeSpecService ?? throw new Exception("not at the main menu");
                    var options = Matchmaking.MatchOptions.Current();
                    if (a.Length > 3 && a[3] != "") options[Matchmaking.MatchOptions.GameModeId] = a[3];
                    string settlement = "Co-op " + DateTime.Now.ToString("yyyy-MM-dd HH'h'mm", CultureInfo.InvariantCulture);
                    NewGameHosting.Start(_gameSceneLoader, new NewGameConfiguration(a[2], Map(a[1]),
                        new MultiplayerNewGameModeSpec(modes.GetDefaultSpec(), Editor.StartingLocationPlayer.MAX_PLAYERS), settlement), options);
                    break;
                }
#if IS_STEAM
                case "waitmatch":
                {
                    // Waits in a quick match's lobby, as Quick match does when nobody's there
                    var configuration = new NewGameConfiguration(a[2], MapFileReference.FromResource(a[1]),
                        new MultiplayerNewGameModeSpec(_gameModeSpecService.GetDefaultSpec(), 2), string.Empty);
                    var picks = Matchmaking.MatchPicks.Create(Players.PlayerIdentity.LocalName, configuration, a[1], null, null);
                    // waitmatch Map Faction [game mode id]
                    if (a.Length > 3 && a[3] != "") picks.options[Matchmaking.MatchOptions.GameModeId] = a[3];
                    Matchmaking.MatchmakingSession.Start(picks, configuration);
                    break;
                }
                case "openmatches":
                    SingletonManager.GetSingleton<Matchmaking.HostBrowser>().Open();
                    break;
                case "pickhost":
                    SingletonManager.GetSingleton<Matchmaking.HostBrowser>()._list.SetSelection(I(a[1]));
                    break;
                case "listmatches":
                    // Each open match as the list has it: who, from which store, and the ways in
                    foreach (var match in Matchmaking.MatchList.Matches)
                    {
                        Plugin.Log($"[Test] Open match {match.picks.name} platform={match.platform} code={match.joinCode} lobby={match.lobby} hosted={match.hosted} compatible={match.compatible} players={match.players}/{match.maxPlayers}");
                    }
                    break;
                case "pickcode":
                {
                    // pickcode CODE: picks the game with that join code in the list
                    var browser = SingletonManager.GetSingleton<Matchmaking.HostBrowser>();
                    int index = Matchmaking.MatchList.Matches.FindIndex(m => m.joinCode == a[1]);
                    if (index < 0) throw new Exception($"no open match with code {a[1]}");
                    browser._list.SetSelection(index);
                    break;
                }
                case "mockmatches":
                    // Made-up hosts for each case the list has to explain, to look at (see Tools/Tests/scenarios/open-matches-mock.sh)
                    Matchmaking.MatchList.ShowMock(MockMatches());
                    break;
                case "templogging":
                    // templogging on|off: this copy's detailed logging, as the setting would, without touching the shared preferences
                    Settings.TemporarilyDebug = a[1] == "on";
                    break;
                case "showincompatible":
                {
                    // Ticks "Show incompatible matches", as a click does
                    var panel = _panelStack._stack.Peek().PanelController.GetPanel();
                    UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.Toggle>(panel, "TutorialToggle").value = true;
                    break;
                }
                case "joinpicked":
                    // The list's Join button
                    SingletonManager.GetSingleton<Matchmaking.HostBrowser>().OnUIConfirmed();
                    break;
                case "matchmods":
                    foreach (var match in Matchmaking.MatchList.Matches)
                    {
                        Plugin.Log($"[Test] {match.picks.name}: {SingletonManager.GetSingleton<Matchmaking.HostBrowser>().Mods(match.mods == null ? null : Matchmaking.MatchMods.Compare(match.mods, Matchmaking.MatchMods.Local))}");
                    }
                    break;
#endif
                case "dumpui":
                {
                    // A game UI template's tree: element types, names and classes
                    var lines = new List<string>();
                    void Walk(UnityEngine.UIElements.VisualElement e, int depth)
                    {
                        lines.Add($"{new string(' ', depth * 2)}{e.GetType().Name} #{e.name} .{string.Join(".", e.GetClasses())}{(e is UnityEngine.UIElements.TextElement t && !string.IsNullOrEmpty(t.text) ? " \"" + t.text + "\"" : "")}");
                        foreach (var child in e.Children()) Walk(child, depth + 1);
                    }
                    Walk(_visualElementLoader.LoadVisualElement(a[1]), 0);
                    Plugin.Log($"[Test] UI {a[1]}:\n{string.Join("\n", lines)}");
                    break;
                }
                case "friendsbox":
                {
                    // friendsbox [on|off]: whether the "Steam friends only" box shows on the New Game page, and with on or off, ticks or clears it as a click would
                    var box = Matchmaking.FriendsOnlyPanel.FriendsOnlyBox;
                    if (box != null && a.Length > 1) UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.Toggle>(box).value = a[1] == "on";
                    bool shown = box != null && box.resolvedStyle.display != UnityEngine.UIElements.DisplayStyle.None;
                    Plugin.Log($"[Test] friendsbox shown {shown} ticked {Matchmaking.FriendsOnlyPanel.FriendsOnly}");
                    break;
                }
                case "click":
                {
                    // A button by name on the panel on top, as a player's click would press it
                    var button = FindButton(a) ?? throw new Exception($"no button {a[1]}");
                    // Only one a player could click: found by name, it may be hidden or under something else
                    string unclickable = Unclickable(button);
                    if (unclickable != null) throw new Exception($"button {a[1]} can't be clicked: {unclickable}");
                    using var click = UnityEngine.UIElements.ClickEvent.GetPooled();
                    click.target = button;
                    // A player's click runs both: the button's clicked handlers, from its pointer going down and up,
                    // and then the ClickEvent's callbacks. The event alone never reaches clicked
                    if (button.enabledInHierarchy) button.clickable?.SimulateSingleClick(click);
                    button.SendEvent(click);
                    break;
                }
                case "selectsave":
                {
                    // selectsave Settlement|Save name: picks a saved game in the Load game box on top, as a player's clicks on the
                    // settlement and then the save would, rather than the first save of the first settlement it opens on
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var box = _panelStack._stack.Peek().PanelController as Timberborn.GameSaveRepositorySystemUI.LoadGameBox ?? throw new Exception("no Load game box on top");
                    int settlement = box._settlementList._settlements.FindIndex(s => s.SettlementName == names[0]);
                    if (settlement < 0) throw new Exception($"no settlement {names[0]}");
                    box._settlementList._settlementListView.SetSelection(settlement);
                    int save = box._saveList._saves.FindIndex(s => s.SaveReference.SaveName == names[1]);
                    if (save < 0) throw new Exception($"no save {names[1]} in {names[0]}");
                    box._saveList._saveListView.SetSelection(save);
                    string selected = box._saveList.TryGetSelectedSave(out var item) ? $"{item.SaveReference.SettlementReference.SettlementName}|{item.SaveReference.SaveName}" : "none";
                    Plugin.Log($"[Test] selectsave: {selected}");
                    break;
                }
                case "layout":
                {
                    // Where an element of the panel on top and its children are laid out
                    var panel = _panelStack._stack.Peek().PanelController.GetPanel();
                    var root = UnityEngine.UIElements.UQueryExtensions.Q(panel, a[1]) ?? throw new Exception($"no {a[1]}");
                    var lines = new List<string>();
                    void Walk(UnityEngine.UIElements.VisualElement e, int depth)
                    {
                        var r = e.worldBound;
                        lines.Add($"{new string(' ', depth * 2)}{e.GetType().Name} #{e.name} .{string.Join(".", e.GetClasses())} y={r.y:0} h={r.height:0} x={r.x:0} w={r.width:0} pos={e.resolvedStyle.position} mt={e.resolvedStyle.marginTop:0} mb={e.resolvedStyle.marginBottom:0}{(e is UnityEngine.UIElements.TextElement t && !string.IsNullOrEmpty(t.text) ? " \"" + t.text + "\"" : "")}");
                        if (depth < 3) foreach (var child in e.Children()) Walk(child, depth + 1);
                    }
                    Walk(root, 0);
                    Plugin.Log($"[Test] Layout {a[1]}:\n{string.Join("\n", lines)}");
                    break;
                }
                case "setfield":
                {
                    // setfield Name value: a number field of the panel on top, as typing it would set it
                    var panel = _panelStack._stack.Peek().PanelController.GetPanel();
                    // A decimal one takes fractions
                    var number = UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.FloatField>(panel, a[1]);
                    if (number != null)
                    {
                        number.value = float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    }
                    var field = UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.IntegerField>(panel, a[1]) ?? throw new Exception($"no field {a[1]}");
                    field.value = int.Parse(a[2]);
                    break;
                }
                case "scrollend":
                {
                    // scrollend Name: a scroll view of the panel on top, scrolled to its end
                    var panel = _panelStack._stack.Peek().PanelController.GetPanel();
                    var list = UnityEngine.UIElements.UQueryExtensions.Q<UnityEngine.UIElements.ScrollView>(panel, a[1]) ?? throw new Exception($"no {a[1]}");
                    list.scrollOffset = new Vector2(0, float.MaxValue);
                    break;
                }
                case "scrollto":
                {
                    // scrollto text: the panel on top scrolled until the first label with that text in it shows
                    string text = string.Join(" ", a.Skip(1));
                    var panel = _panelStack._stack.Peek().PanelController.GetPanel();
                    var label = UnityEngine.UIElements.UQueryExtensions.Query<UnityEngine.UIElements.Label>(panel)
                        .Where(l => l.text != null && l.text.Contains(text)).First() ?? throw new Exception($"no label with {text}");
                    var view = label.GetFirstAncestorOfType<UnityEngine.UIElements.ScrollView>() ?? throw new Exception("not in a scroll view");
                    view.ScrollTo(label);
                    break;
                }
                case "compatsettings":
                {
                    // Settings added through the calls mods built before the Game Modes mod use, and which games they show for:
                    // A a game alone in PvE, B a PvE game with others, C a Co-op game with others
                    var kinds = new[] { new GameModes.GameKind("pve", true), new GameModes.GameKind("pve", false), new GameModes.GameKind("coop", false) };
                    var cases = new (string Id, string[] Modes)[]
                    {
                        ("all", null), ("alone", new[] { "bb.alone" }), ("others", new[] { "bb.others" }),
                        ("pve", new[] { "pve" }), ("alonepve", new[] { "bb.alone:pve" }),
                    };
                    foreach (var (id, modes) in cases)
                    {
                        Modding.ModBridge.AddGameToggle("test.compat." + id, "Test", "Test." + id, null, true, modes);
                        var setting = GameModes.GameSettings.Find("test.compat." + id);
                        Plugin.Log($"[Test] compat {id}: A={setting.AppliesTo(kinds[0])} B={setting.AppliesTo(kinds[1])} C={setting.AppliesTo(kinds[2])}");
                    }
                    break;
                }
                case "gamesetting":
                {
                    // gamesetting id value: this player's pick for new games, as the Customize list would set it
                    GameModes.GameSettings.Pick(a[1], a[2]);
                    break;
                }
                case "gamemode":
                    // gamemode id: the game mode picked on the New Game page, for the game it's making (alone or with others)
                    GameModes.Modes.Pick(a[1], GameModes.Modes.PageAlone());
                    break;
                case "matchoption":
                {
                    // matchoption id value: a pick in a column next to the difficulties, like the game mode
                    Matchmaking.MatchOptions.Pick(a[1], a[2]);
                    break;
                }
                case "snap":
                    ScreenCapture.CaptureScreenshot(a[1]);
                    break;
                case "joinmatch":
                {
                    MatchHooks.RaiseStarting(a[1], true, false);
                    (_clientConnectionService ?? throw new Exception("not at the main menu")).TryToConnect(a.Length > 2 ? a[2] : "127.0.0.1");
                    break;
                }
                case "place":
                {
                    Orientation orientation = a.Length > 5 ? a[5] switch { "90" => Orientation.Cw90, "180" => Orientation.Cw180, "270" => Orientation.Cw270, _ => Orientation.Cw0 } : Orientation.Cw0;
                    Record(new BuildingPlacedEvent()
                    {
                        prefabName = a[1],
                        coordinates = new Vector3Int(I(a[2]), I(a[3]), I(a[4])),
                        orientation = orientation,
                        instant = a.Contains("instant"),
                    });
                    break;
                }
                case "loadsave":
                {
                    // loadsave Settlement|Save name (a saved game, loaded alone, as the Load game screen does). loadsave
                    // Settlement|Save name|later: started a frame later from a coroutine on the scene loader's behaviour, as
                    // a resync's load is (TimeoutUtils.RunAfterFrames, see RehostingService.SaveRehostFile)
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var saves = Get<Timberborn.GameSaveRepositorySystem.GameSaveRepository>();
                    var settlement = new Timberborn.GameSaveRepositorySystem.SettlementReference(names[0], saves.DefaultSaveDirectory);
                    var save = new Timberborn.GameSaveRepositorySystem.SaveReference(names[1], settlement);
                    var loader = _gameSceneLoader;
                    if (names.Length > 2 && names[2] == "later")
                        BeaverBuddies.Util.TimeoutUtils.RunAfterFrames(ServerHostingUtils.GetMonoBehaviour(loader._sceneLoader), () => loader.StartSaveGame(save));
                    else loader.StartSaveGame(save);
                    break;
                }
                case "hostsave":
                {
                    // hostsave Settlement|Save name: a saved game loaded to be hosted in place, as a new game hosted is (its server up
                    // before it loads, no second load when the host starts it)
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var saves = Get<Timberborn.GameSaveRepositorySystem.GameSaveRepository>();
                    var settlement = new Timberborn.GameSaveRepositorySystem.SettlementReference(names[0], saves.DefaultSaveDirectory);
                    HarnessFlags.HostsMatch = true;
                    NewGameHosting.Pending = true;
                    NewGameHosting.PrepareServer();
                    _gameSceneLoader.StartSaveGame(new Timberborn.GameSaveRepositorySystem.SaveReference(names[1], settlement));
                    break;
                }
                case "hostsavewait":
                {
                    // hostsavewait Settlement|Save name: hostsave, but the load only once a guest has connected, 3 s after:
                    // the guest joins with no game loaded, as with a lobby kept at the main menu
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var saves = Get<Timberborn.GameSaveRepositorySystem.GameSaveRepository>();
                    var settlement = new Timberborn.GameSaveRepositorySystem.SettlementReference(names[0], saves.DefaultSaveDirectory);
                    HarnessFlags.HostsMatch = true;
                    NewGameHosting.Pending = true;
                    NewGameHosting.PrepareServer();
                    _loadWhenJoined = new Timberborn.GameSaveRepositorySystem.SaveReference(names[1], settlement);
                    _joinedAt = -1;
                    _hooked = false;
                    _guestWaiting = false;
                    Plugin.Log("[Test] hostsavewait: the server up, the load waiting for a guest");
                    break;
                }
                case "hostsaveflow":
                {
                    // hostsaveflow Settlement|Save name: the Load game box's Host, at the main menu or in a game: the save is loaded
                    // for the host to wait in, and again when it starts (see SavedGameHosting)
                    string[] names = string.Join(" ", a.Skip(1)).Split('|');
                    var saves = Get<Timberborn.GameSaveRepositorySystem.GameSaveRepository>();
                    var settlement = new Timberborn.GameSaveRepositorySystem.SettlementReference(names[0], saves.DefaultSaveDirectory);
                    ServerHostingUtils.LoadIfSaveValidAndHostLoaded(Get<Timberborn.GameSaveRepositorySystemUI.ValidatingGameLoader>(), Get<DialogBoxShower>(),
                        new Timberborn.GameSaveRepositorySystem.SaveReference(names[1], settlement));
                    break;
                }
                case "mapeditor":
                    // A new map in the map editor, this many tiles a side
                    Get<Timberborn.MapEditorSceneLoading.MapEditorSceneLoader>().StartNewMapInstantly(new Vector2Int(I(a[1]), I(a[1])));
                    break;
                case "newgame":
                    // newgame Map Faction [game mode id]: alone in that mode, as the New Game screens' Start would start it
                    if (a.Length > 3 && a[3] != "")
                    {
                        GameModes.Modes.Pick(a[3], alone: true);
                        GameModes.Modes.StartWith(a[3], alone: true);
                    }
                    _gameSceneLoader.StartNewGameInstantly(a[2], Map(a[1]), "Harness " + DateTime.Now.ToString("HH'h'mm", CultureInfo.InvariantCulture));
                    break;
                case "buildnow":
                {
                    var spec = Get<Timberborn.Buildings.BuildingService>().GetBuildingTemplate(a[1]) ?? throw new Exception($"no building {a[1]}");
                    Orientation orientation = a.Length > 5 ? a[5] switch { "90" => Orientation.Cw90, "180" => Orientation.Cw180, "270" => Orientation.Cw270, _ => Orientation.Cw0 } : Orientation.Cw0;
                    // buildnow Name x y z [rotation] [site]: finished, unless it's to be a site the builders build
                    BuildingPlacedEvent.InstantOverride = !(a.Length > 6 && a[6] == "site");
                    try
                    {
                        Get<Timberborn.BlockObjectTools.BlockObjectPlacerService>().GetMatchingPlacer(spec.GetSpec<BlockObjectSpec>())
                            .Place(new Timberborn.EntitySystem.EntitySetup.Builder(spec.Blueprint),
                                new Placement(new Vector3Int(I(a[2]), I(a[3]), I(a[4])), orientation, FlipMode.Unflipped));
                    }
                    finally
                    {
                        BuildingPlacedEvent.InstantOverride = null;
                    }
                    break;
                }
                case "infect":
                case "workers":
                {
                    var workplace = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.WorkSystem.Workplace>()).FirstOrDefault(w => w) ?? throw new Exception("no workplace there");
                    foreach (var worker in workplace.AssignedWorkers.ToList())
                    {
                        var contaminable = worker.GetComponent<Timberborn.BeaverContaminationSystem.Contaminable>();
                        if (a[0] == "infect") contaminable?.Contaminate();
                        Plugin.Log($"[Test] {workplace.GameObject.name} worker {ReplayEvent.GetEntityID(worker)} infected={contaminable?.IsContaminated}");
                    }
                    Plugin.Log($"[Test] {workplace.GameObject.name}: {workplace.NumberOfAssignedWorkers} of {workplace.DesiredWorkers}");
                    break;
                }
                case "where":
                {
                    // The District Centers, and the building at x y z if given: place and doorstep
                    var objects = Get<Timberborn.GameDistricts.DistrictCenterRegistry>().AllDistrictCenters.Select(d => d.GetComponent<BlockObject>()).ToList();
                    if (a.Length > 3) objects.AddRange(Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))));
                    foreach (BlockObject o in objects.Distinct())
                    {
                        string door = o.HasEntrance ? o.PositionedEntrance.DoorstepCoordinates.ToString() : "-";
                        Plugin.Log($"[Test] {o.GameObject.name} at {o.Coordinates} {o.Orientation}, finished={o.IsFinished}, doorstep {door}");
                    }
                    break;
                }
                case "send":
                {
                    // The workers of the building at the first tile ordered to the second, through
                    // Timber Empires' own order event, as its command tool sends them
                    var workplace = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.WorkSystem.Workplace>()).FirstOrDefault(w => w) ?? throw new Exception("no workplace there");
                    Type type = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("TimberEmpires.Warriors.WarriorOrderEvent")).FirstOrDefault(t => t != null)
                        ?? throw new Exception("Timber Empires isn't loaded");
                    object order = Activator.CreateInstance(type);
                    type.GetField("warriorIDs").SetValue(order, workplace.AssignedWorkers.Select(ReplayEvent.GetEntityID).ToList());
                    type.GetField("target").SetValue(order, CoordinateSystem.GridToWorldCentered(new Vector3Int(I(a[4]), I(a[5]), I(a[6]))));
                    // send ... [attack|move|queue|patrol|halt|clear]: attacks unless told how else
                    string how = a.Length > 7 ? a[7] : "attack";
                    type.GetField("attack").SetValue(order, how == "attack" || how == "queue" || how == "patrol");
                    type.GetField("queue").SetValue(order, how == "queue");
                    type.GetField("patrol").SetValue(order, how == "patrol");
                    type.GetField("halt").SetValue(order, how == "halt");
                    type.GetField("clear").SetValue(order, how == "clear");
                    // Timber Empires' events travel inside ours, as its bridge sends them
                    Record(new Modding.ModEvent() { mod = "timberempires", payload = order });
                    break;
                }
                case "board":
                {
                    // board x y z cx cy cz: the workers of the building at the first tile climb into the machine at the second
                    var workplace = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.WorkSystem.Workplace>()).FirstOrDefault(w => w) ?? throw new Exception("no workplace there");
                    var machine = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[4]), I(a[5]), I(a[6]))).FirstOrDefault(o => o) ?? throw new Exception("no machine there");
                    Type type = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("TimberEmpires.Warriors.CrewBoardEvent")).FirstOrDefault(t => t != null)
                        ?? throw new Exception("Timber Empires isn't loaded");
                    object board = Activator.CreateInstance(type);
                    type.GetField("warriorIDs").SetValue(board, workplace.AssignedWorkers.Select(ReplayEvent.GetEntityID).ToList());
                    type.GetField("crewID").SetValue(board, ReplayEvent.GetEntityID(machine));
                    Record(new Modding.ModEvent() { mod = "timberempires", payload = board });
                    break;
                }
                case "look":
                {
                    // The camera on a tile, closer in if a zoom level is given
                    var camera = Get<Timberborn.CameraSystem.CameraService>();
                    camera.MoveTargetTo(CoordinateSystem.GridToWorldCentered(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))));
                    if (a.Length > 4) camera.ZoomLevel = float.Parse(a[4], CultureInfo.InvariantCulture);
                    break;
                }
                case "layer":
                    // The layer tool's level, or all levels shown with none given
                    if (a.Length > 1) Get<Timberborn.LevelVisibilitySystem.ILevelVisibilityService>().SetMaxVisibleLevel(I(a[1]));
                    else Get<Timberborn.LevelVisibilitySystem.ILevelVisibilityService>().ResetMaxVisibleLevel();
                    break;
                case "fakecursor":
                {
                    // fakecursor id x y z [height]: another player's cursor held on that tile, height above the tile's floor
                    float h = a.Length > 5 ? float.Parse(a[5], CultureInfo.InvariantCulture) : 0f;
                    Vector3 world = CoordinateSystem.GridToWorld(new Vector3(I(a[2]) + 0.5f, I(a[3]) + 0.5f, I(a[4]) + h));
                    Get<Cursors.PlayerCursorService>()._cursors[a[1]] = new Cursors.RemoteCursor
                    {
                        DisplayedPosition = world,
                        TargetPosition = world,
                        Color = Color.red,
                        Visible = true,
                        LastMessageTime = float.PositiveInfinity,
                    };
                    Plugin.Log($"[Test] Fake cursor {a[1]} at {world}");
                    break;
                }
                case "cursors":
                    foreach (var c in Get<Cursors.PlayerCursorService>().Cursors)
                        Plugin.Log($"[Test] Cursor {(a.Length > 1 ? a[1] : "")} alpha {c.Alpha:0.00}");
                    break;
                case "train":
                    // On every machine, through an event, so they stay in step
                    Record(new HarnessEvent() { command = string.Join(" ", a) });
                    break;
                case "slots":
                {
                    // A workplace's wanted workers, through the same calls as its panel's buttons
                    var workplace = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.WorkSystem.Workplace>()).FirstOrDefault(w => w) ?? throw new Exception("no workplace there");
                    int wanted = I(a[4]);
                    for (int i = workplace.DesiredWorkers; i > wanted; i--) workplace.DecreaseDesiredWorkers();
                    for (int i = workplace.DesiredWorkers; i < wanted; i++) workplace.IncreaseDesiredWorkers();
                    break;
                }
                case "speedsolo":
                    Get<Timberborn.TimeSystem.SpeedManager>().ChangeSpeed(float.Parse(a[1], CultureInfo.InvariantCulture));
                    break;
                case "build":
                {
                    var spec = Replay.GetSingleton<Timberborn.Buildings.BuildingService>().GetBuildingTemplate(a[1]) ?? throw new Exception($"no building {a[1]}");
                    var blockObjectSpec = spec.GetSpec<BlockObjectSpec>();
                    Orientation orientation = a.Length > 5 ? a[5] switch { "90" => Orientation.Cw90, "180" => Orientation.Cw180, "270" => Orientation.Cw270, _ => Orientation.Cw0 } : Orientation.Cw0;
                    Replay.GetSingleton<Timberborn.BlockObjectTools.BlockObjectPlacerService>().GetMatchingPlacer(blockObjectSpec)
                        .Place(new Timberborn.EntitySystem.EntitySetup.Builder(spec.Blueprint),
                            new Placement(new Vector3Int(I(a[2]), I(a[3]), I(a[4])), orientation, FlipMode.Unflipped));
                    break;
                }
                case "center":
                {
                    // Where the camera looks, which is the ground in the middle of the screen
                    Vector3 target = Get<Timberborn.CameraSystem.CameraService>().Target;
                    Plugin.Log($"[Test] Center: {CoordinateSystem.WorldToGridInt(target)}");
                    break;
                }
                case "delete":
                {
                    var blocks = Replay.GetSingleton<IBlockService>();
                    List<string> ids = blocks.GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Where(o => o.GetComponent<BuildingSpec>() != null)
                        .Select(ReplayEvent.GetEntityID).Distinct().ToList();
                    if (ids.Count == 0) throw new Exception("no building there");
                    Record(new BuildingsDeconstructedEvent() { entityIDs = ids });
                    break;
                }
                case "tooldelete":
                {
                    // The demolish tool, as a player confirms it over a tile
                    var tool = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.DeconstructionSystemUI.BuildingDeconstructionTool>().FirstOrDefault()
                        ?? throw new Exception("no demolish tool");
                    var blocks = Replay.GetSingleton<IBlockService>();
                    var objects = blocks.GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Where(o => o.GetComponent<BuildingSpec>() != null).Distinct().ToList();
                    if (objects.Count == 0) throw new Exception("no building there");
                    tool._temporaryBlockObjects.AddRange(objects);
                    tool.DeleteBlockObjects();
                    Plugin.Log($"[Test] Tool deleted {objects.Count} at {a[1]} {a[2]} {a[3]}");
                    break;
                }
                case "findresources":
                {
                    // findresources x y r size min: the size-by-size square, its corner within r of x y, with the most
                    // unmarked natural resources the demolish resources tool can mark and a district's builders can
                    // reach (on its roads' spill, as ReachableDemolishable asks), min at least, half of them at least
                    // in each half of its rows: "x0 y0 x1 y1 count", or "none"
                    int x = I(a[1]), y = I(a[2]), r = I(a[3]), size = I(a[4]), min = I(a[5]);
                    var districts = Get<Timberborn.Navigation.IDistrictService>();
                    var resources = Demolishables().Where(b => !b.GetComponent<Timberborn.Demolishing.Demolishable>().IsMarked
                            && districts.IsOnInstantDistrictRoadSpill(b.GetComponent<BlockObjectCenter>().WorldCenterGrounded))
                        .Select(b => b.Coordinates).ToList();
                    string best = null;
                    int most = 0;
                    for (int y0 = y - r; y0 <= y + r; y0++)
                        for (int x0 = x - r; x0 <= x + r; x0++)
                        {
                            var inside = resources.Where(c => c.x >= x0 && c.x < x0 + size && c.y >= y0 && c.y < y0 + size).ToList();
                            int top = inside.Count(c => c.y < y0 + size / 2);
                            if (inside.Count < min || inside.Count <= most || top < min / 2 || inside.Count - top < min / 2) continue;
                            most = inside.Count;
                            best = $"{x0} {y0} {x0 + size - 1} {y0 + size - 1} {most}";
                        }
                    Plugin.Log($"[Test] {string.Join(" ", a)}: {best ?? "none"}");
                    break;
                }
                case "markresources":
                {
                    // markresources x0 y0 x1 y1 [gone]: the demolish resources tool dragged over the rectangle, as a player's
                    // drag ends; gone, with one more that's no longer there by the time it plays, as a builder took it since
                    var tool = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.DemolishingUI.DemolishableSelectionTool>().FirstOrDefault()
                        ?? throw new Exception("no demolish resources tool");
                    var objects = Demolishables().Where(b => InRectangle(b, a)).ToList();
                    if (a.Length > 5 && a[5] == "gone")
                    {
                        // Made up, not Guid.NewGuid(), which draws on the game's random numbers
                        var ids = objects.Select(b => b.GetComponent<Timberborn.EntitySystem.EntityComponent>().EntityId).ToList();
                        ids.Add(Guid.Parse("00000000-0000-0000-0000-00000000dead"));
                        Record(new ClearResourcesMarkedEvent() { blocks = ids, start = Corner(a[1], a[2]), end = Corner(a[3], a[4]), markForDemolition = true });
                    }
                    else tool.ActionCallback(objects, Corner(a[1], a[2]), Corner(a[3], a[4]), true, true);
                    Plugin.Log($"[Test] {string.Join(" ", a)}: {objects.Count} marked");
                    break;
                }
                case "workertick":
                {
                    // workertick x y z: the next tick has the workplace there take its district's worker type, as a district
                    // taking it over does, which is game logic and mustn't go out as a player's action; the first
                    // district's, for one no path joins to one yet. Its type is already that, so nothing changes, on
                    // this copy alone either
                    var workplace = ComponentAt<Timberborn.WorkSystem.WorkplaceWorkerType>(a);
                    var district = workplace._districtBuilding.InstantDistrict ?? workplace._districtBuilding.ConstructionDistrict
                        ?? Get<Timberborn.GameDistricts.DistrictCenterRegistry>().AllDistrictCenters.FirstOrDefault()
                        ?? throw new Exception("no district");
                    workplace._wasSet = false;
                    LeverWatch.InTick(() =>
                    {
                        workplace.SetWorkerTypeToDistrict(district);
                        Plugin.Log($"[Test] Worker type set to the district's from inside the tick: {workplace.WorkerType}");
                    });
                    break;
                }
                case "floodgate":
                {
                    // floodgate x y z height <h|same> | sync <on|off|same>: as its panel's height buttons and its
                    // synchronization toggle do; same, the value it has already
                    var floodgate = ComponentAt<Timberborn.WaterBuildings.Floodgate>(a);
                    if (a[4] == "height") floodgate.SetHeightAndSynchronize(a[5] == "same" ? floodgate.Height : float.Parse(a[5], CultureInfo.InvariantCulture));
                    else if (a[4] == "sync") floodgate.ToggleSynchronization(a[5] == "same" ? floodgate.IsSynchronized : a[5] == "on");
                    else throw new Exception("height or sync?");
                    Plugin.Log($"[Test] {string.Join(" ", a)}: height {floodgate.Height}, synchronized {floodgate.IsSynchronized}");
                    break;
                }
                case "distribution":
                {
                    // distribution x y n export <t|same> | import <Disabled|Auto|Forced|same> | default: the nth good (of
                    // however many) of the district whose center is nearest x y, set as its distribution panel does;
                    // same, the value it has already
                    var at = new Vector2(I(a[1]), I(a[2]));
                    var center = Get<Timberborn.GameDistricts.DistrictCenterRegistry>().AllDistrictCenters
                        .OrderBy(d => Vector2.Distance(at, new Vector2(d.GetComponent<BlockObject>().Coordinates.x, d.GetComponent<BlockObject>().Coordinates.y)))
                        .FirstOrDefault() ?? throw new Exception("no district");
                    var goods = center.GetComponent<Timberborn.DistributionSystem.DistrictDistributionSetting>().GoodDistributionSettings;
                    if (goods.Count == 0) throw new Exception("no goods");
                    var good = goods[I(a[3]) % goods.Count];
                    switch (a[4])
                    {
                        case "export": good.SetExportThreshold(a[5] == "same" ? good.ExportThreshold : float.Parse(a[5], CultureInfo.InvariantCulture)); break;
                        case "import":
                            good.SetImportOption(a[5] == "same" ? good.ImportOption
                                : (Timberborn.DistributionSystem.ImportOption)Enum.Parse(typeof(Timberborn.DistributionSystem.ImportOption), a[5]));
                            break;
                        case "default": good.SetDefault(); break;
                        default: throw new Exception("export, import or default?");
                    }
                    Plugin.Log($"[Test] {string.Join(" ", a)}: {good.GoodId} export {good.ExportThreshold}, import {good.ImportOption}");
                    break;
                }
                case "autosaver":
                {
                    // How this game autosaves: every so many minutes, keeping so many, and whether one due now waits;
                    // and the player's settings, for a game hosted or joined (see Connect.Autosaves)
                    var autosaver = Get<Timberborn.Autosaving.Autosaver>();
                    var spec = autosaver._autosaverSpec;
                    string every = spec.FrequencyInMinutes.ToString(CultureInfo.InvariantCulture);
                    Plugin.Log($"[Test] autosaver: every {every} min, keeps {spec.AutosavesPerSettlement}, waits {(autosaver.IsNotBlocked() ? "no" : "yes")}; " +
                        $"settings {Settings.AutosaveMinutes.ToString(CultureInfo.InvariantCulture)} min, {Settings.AutosavesKept}, skip paused {Settings.SkipPausedAutosaves}");
                    break;
                }
                case "nudge":
                {
                    // nudge: a beaver moved a hair on this copy alone, as a rounding difference could leave one, so this
                    // copy's walker positions differ from the others' and nothing else does, yet
                    var walker = Get<Timberborn.EntitySystem.EntityRegistry>().Entities.Where(e => e)
                        .Select(e => e.GetComponent<Timberborn.WalkingSystem.Walker>()).FirstOrDefault(w => w && w.PathFollower != null)
                        ?? throw new Exception("no beaver");
                    walker.PathFollower._transform.position += new Vector3(0.001f, 0, 0);
                    Plugin.Log($"[Test] Nudged {ReplayEvent.GetEntityID(walker)} at tick {Replay.TicksSinceLoad}");
                    break;
                }
                case "priority":
                {
                    // priority x0 y0 x1 y1 VeryLow|Low|Normal|High|VeryHigh: the builders' priority tool for that priority
                    // dragged over the rectangle, as a player's drag ends: how many it sets, and how many had it already
                    var priority = (Timberborn.PrioritySystem.Priority)Enum.Parse(typeof(Timberborn.PrioritySystem.Priority), a[5]);
                    var tool = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.BuilderPrioritySystemUI.BuilderPriorityTool>().FirstOrDefault(t => t._priority == priority)
                        ?? throw new Exception($"no {priority} priority tool");
                    var objects = Get<Timberborn.EntitySystem.EntityRegistry>().Entities.Where(e => e)
                        .Select(e => e.GetComponent<BlockObject>())
                        .Where(b => b && b.GetComponent<Timberborn.BuilderPrioritySystem.BuilderPrioritizable>() != null && InRectangle(b, a))
                        .OrderBy(b => b.Coordinates.y).ThenBy(b => b.Coordinates.x).ThenBy(b => b.Coordinates.z).ToList();
                    var targets = objects.Select(b => b.GetComponent<Timberborn.BuilderPrioritySystem.BuilderPrioritizable>()).Where(p => p.Enabled).ToList();
                    int already = targets.Count(p => p.Priority == priority);
                    tool.ActionCallback(objects, Corner(a[1], a[2]), Corner(a[3], a[4]), true, true);
                    Plugin.Log($"[Test] {string.Join(" ", a)}: {targets.Count} to set, {already} already {priority}");
                    break;
                }
                case "demolishjobs":
                {
                    // The demolish jobs builders look through, in their order, by priority from the highest: each as its
                    // entity's id, first 8 characters. Builders take the closest, and the first of those equally close
                    var jobs = Get<Timberborn.Demolishing.DemolishJobs>()._jobs;
                    var queues = jobs.Where(q => q.Value.Count > 0).OrderByDescending(q => q.Key)
                        .Select(q => $"{q.Key} {string.Join(",", q.Value.Select(j => ReplayEvent.GetEntityID(j)?.Substring(0, 8)))}");
                    Plugin.Log($"[Test] demolishjobs: {string.Join("; ", queues)}");
                    break;
                }
                case "ghosts":
                {
                    // The previews showing
                    foreach (Transform child in Get<Timberborn.BlockObjectTools.PreviewFactory>()._parent)
                    {
                        if (child.gameObject.activeSelf) Plugin.Log($"[Test] Showing preview {child.name} at {child.position}");
                    }
                    break;
                }
                case "fogghosts":
                {
                    // TimberEmpires' frozen copies of what went into the fog
                    GameObject memory = GameObject.Find("TimberEmpires.FogMemory");
                    if (!memory) { Plugin.Log("[Test] No fog memory"); break; }
                    foreach (Transform ghost in memory.transform)
                    {
                        Vector3 p = ghost.childCount > 0 ? ghost.GetChild(0).position : ghost.position;
                        Plugin.Log($"[Test] Fog ghost {ghost.name} near {CoordinateSystem.WorldToGridInt(p)}");
                    }
                    break;
                }
                case "preview":
                {
                    // The placement preview the build tool would show there, and why it's that color
                    _previewPlacer?.HideAllPreviews();
                    var spec = Replay.GetSingleton<Timberborn.Buildings.BuildingService>().GetBuildingTemplate(a[1]) ?? throw new Exception($"no building {a[1]}");
                    Orientation orientation = a.Length > 5 ? a[5] switch { "90" => Orientation.Cw90, "180" => Orientation.Cw180, "270" => Orientation.Cw270, _ => Orientation.Cw0 } : Orientation.Cw0;
                    var placement = new Placement(new Vector3Int(I(a[2]), I(a[3]), I(a[4])), orientation, FlipMode.Unflipped);
                    _previewPlacer = Get<Timberborn.BlockObjectTools.PreviewPlacerFactory>().Create(spec.GetSpec<PlaceableBlockObjectSpec>());
                    _previewPlacer.ShowPreviews(new[] { placement });
                    var validator = Get<BlockValidator>();
                    foreach (var preview in _previewPlacer.Previews)
                    {
                        if (!preview.GameObject.activeSelf) continue;
                        var block = preview.BlockObject;
                        var bad = new List<string>();
                        foreach (Block b in block.PositionedBlocks.GetAllBlocks())
                        {
                            if (!validator.BlockValid(b, false, false)) bad.Add($"{b.Coordinates} fits:{validator.FitsInMap(b, false)} object:{validator.BlockConflictsWithExistingObject(b)} above:{validator.BlockConflictsWithBlockAbove(b)} below:{validator.BlockConflictsWithBlocksBelow(b)} terrain:{validator.BlockConflictsWithTerrain(b)} matter:{validator.BlockConflictsWithMatterBelow(b, false)}");
                        }
                        Plugin.Log($"[Test] Preview {preview.GameObject.name} {preview.PreviewState.IsBuildable} valid={block.IsValid()} blocks={validator.BlocksValid(block.PositionedBlocks)} service={Get<BlockObjectValidationService>().IsValid(block)} warning='{_previewPlacer.WarningText}' bad=[{string.Join("; ", bad)}]");
                    }
                    _previewPlacer.HideAllPreviews();
                    // A preview's range area goes when its build tool closes, and no tool was opened
                    // for this one: taken off here, or it stays on the ground
                    Get<Timberborn.RangedEffectBuildingUI.BuildingWithRangeUpdateService>().RemovePreview();
                    break;
                }
                case "tool":
                {
                    // The build tool for a template, its preview over a tile, and a click there with "click"; with
                    // "hover", the pointer stays there until the tool is put away, as a player's does after a click
                    var tool = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.BlockObjectTools.BlockObjectTool>()
                        .FirstOrDefault(t => t.Template.GetSpec<Timberborn.TemplateSystem.TemplateSpec>().TemplateName == a[1]) ?? throw new Exception($"no tool for {a[1]}");
                    var tools = Get<Timberborn.ToolSystem.ToolService>();
                    if (tools.ActiveTool != tool) tools.SwitchTool(tool);
                    var placement = new Placement(new Vector3Int(I(a[2]), I(a[3]), I(a[4])), Orientation.Cw0, FlipMode.Unflipped);
                    tool.PreviewCallback(new[] { placement });
                    foreach (var preview in tool._previewPlacer.Previews)
                    {
                        if (preview.GameObject.activeSelf) Plugin.Log($"[Test] Tool preview {preview.GameObject.name} at {preview.BlockObject.Coordinates} {preview.PreviewState.IsBuildable} valid={preview.BlockObject.IsValid()} warning='{tool.WarningText}'");
                    }
                    if (a.Contains("click")) tool.ActionCallback(new[] { placement });
                    if (a.Contains("hover"))
                    {
                        // The frame after a placement shows nothing, the one after that the preview
                        ToolHoverPatcher.Held = (tool, placement);
                        tool.PreviewCallback(new[] { placement });
                        tool.PreviewCallback(new[] { placement });
                        Plugin.Log($"[Test] Tool hover: shown {tool._previewPlacer.Previews.Any(p => p.GameObject.activeSelf)}; districts: {DistrictCenters()}");
                    }
                    break;
                }
                case "pile":
                    // pile x y z Good amount: a pile of recovered goods there, on every machine as a player's action
                    Record(new HarnessEvent() { command = string.Join(" ", a) });
                    break;
                case "eventchurn":
                {
                    // eventchurn n: n handlers of entity deletions come and go on this copy alone, as the batch control
                    // window's tabs do as a player opens and closes it
                    var bus = Get<EventBus>();
                    var churn = Enumerable.Range(0, I(a[1])).Select(_ => new DeletionListener()).ToList();
                    foreach (var listener in churn) bus.Register(listener);
                    foreach (var listener in churn) bus.Unregister(listener);
                    Plugin.Log($"[Test] eventchurn {a[1]}: done");
                    break;
                }
                case "heap":
                {
                    // The managed heap after a full collection: what's alive, and what Mono holds for it
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Plugin.Log($"[Test] heap: collected {GC.GetTotalMemory(true) >> 20} MB, Mono used {UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() >> 20} MB of {UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20} MB, {GC.CollectionCount(0)} collections, GC mode {UnityEngine.Scripting.GarbageCollector.GCMode}, incremental {UnityEngine.Scripting.GarbageCollector.isIncremental}");
                    break;
                }
                case "stall":
                    // stall ms: this frame takes that much longer, between the parts of a tick, as a long collection's does
                    System.Threading.Thread.Sleep(I(a[1]));
                    Plugin.Log($"[Test] stalled {a[1]} ms");
                    break;
                case "arch":
                    // What this copy plays as: an Intel Mac's game under Rosetta says X64, and a processor of Rosetta's
                    Plugin.Log($"[Test] arch: process {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}, processor {UnityEngine.SystemInfo.processorType}");
                    break;
                case "mem":
                    // The managed heap as it is, uncollected: Mono's used and reserved sizes and the collections so far
                    Plugin.Log($"[Test] mem: Mono used {UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() >> 20} MB of {UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20} MB, {GC.CollectionCount(0)} collections, GC mode {UnityEngine.Scripting.GarbageCollector.GCMode}");
                    break;
                case "gcmode":
                    // gcmode Enabled|Disabled|Manual: what runs the garbage collector (Manual: only GC.Collect does)
                    UnityEngine.Scripting.GarbageCollector.GCMode = (UnityEngine.Scripting.GarbageCollector.Mode)Enum.Parse(typeof(UnityEngine.Scripting.GarbageCollector.Mode), a[1]);
                    Plugin.Log($"[Test] gcmode: {UnityEngine.Scripting.GarbageCollector.GCMode}");
                    break;
                case "gctime":
                {
                    // One full collection, timed, as one at each autosave would be
                    long before = UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    GC.Collect();
                    watch.Stop();
                    Plugin.Log($"[Test] gctime: {watch.ElapsedMilliseconds} ms, Mono used {before >> 20} MB before and {UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() >> 20} MB after, of {UnityEngine.Profiling.Profiler.GetMonoHeapSizeLong() >> 20} MB, {GC.CollectionCount(0)} collections, GC mode {UnityEngine.Scripting.GarbageCollector.GCMode}");
                    break;
                }
                case "scenes":
                {
                    // Whether the games before this one are gone: a weak reference to each game's event bus, kept as it's first
                    // asked about, and how many of the earlier ones a full collection leaves alive. scenes deep: five rounds of
                    // collecting and finalizing first, as a chain of objects with finalizers lets go of one more each round
                    var bus = CurrentBus();
                    if (bus != null && !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) SceneBuses.Add(new WeakReference(bus));
                    bus = null;
                    for (int round = a.Length > 1 && a[1] == "deep" ? 5 : 1; round > 0; round--)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                    }
                    GC.Collect();
                    var current = CurrentBus();
                    int earlier = SceneBuses.Count(w => !ReferenceEquals(w.Target, current));
                    int alive = SceneBuses.Count(w => w.IsAlive && !ReferenceEquals(w.Target, current));
                    // Which ones, numbered from 1 in the order they were first asked about
                    var which = SceneBuses.Select((w, i) => (w, i)).Where(p => p.w.IsAlive && !ReferenceEquals(p.w.Target, current)).Select(p => p.i + 1);
                    Plugin.Log($"[Test] scenes: {alive} of {earlier} earlier games alive [alive: {string.Join(" ", which)}] ({GC.CollectionCount(0)} collections)");
                    break;
                }
                case "roots":
                {
                    // What keeps the earliest earlier game "scenes" saw alive: the shortest chain of fields to its event bus from
                    // a static field of any assembly or from a live behaviour, not through this game's singletons. A walk of the
                    // heap, off the main thread, said when it ends. Of a ConditionalWeakTable it follows a value once it has
                    // reached its key, as the collector does, and it holds nothing once it ends
                    var current = Get<EventBus>();
                    object old = SceneBuses.Select(w => w.Target).FirstOrDefault(t => t != null && !ReferenceEquals(t, current));
                    if (old == null)
                    {
                        Plugin.Log("[Test] roots: no earlier game alive");
                        break;
                    }
                    var target = new WeakReference(old);
                    old = null;
                    var walk = new HeapWalk(target, WalkRoots(), Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>().Append(current));
                    new System.Threading.Thread(walk.Run) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
                    Plugin.Log("[Test] roots: walking");
                    break;
                }
                case "stackscan":
                {
                    // The walk of roots, but from the objects the main thread's stack points into, alone (StackScan): an
                    // earlier game reached from them, and from no static field or live object (roots), is held from the
                    // stack. The stack is read first, before this frame holds the earlier game itself
                    var stack = StackScan.MainThreadObjects(out string summary);
                    Plugin.Log($"[Test] stackscan: {summary}");
                    var current = Get<EventBus>();
                    var target = new WeakReference(SceneBuses.Select(w => w.Target).FirstOrDefault(t => t != null && !ReferenceEquals(t, current)));
                    if (!target.IsAlive)
                    {
                        Plugin.Log("[Test] stackscan: no earlier game alive");
                        break;
                    }
                    var walk = new HeapWalk(target, stack, Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>().Append(current), "stackscan");
                    new System.Threading.Thread(walk.Run) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
                    break;
                }
                case "stackfreeall":
                {
                    // stackfreeall [dry]: the first game's own objects worked out off the main thread (every object its event
                    // bus reaches that no static, live behaviour or this game reaches), then, at the start of an update once
                    // that's done, every word on every thread's stack and in every other thread's registers pointing at one of
                    // them zeroed (dry: only counted), the heap collected, and whether the first game is alive. No search bound:
                    // a word pointing anywhere into the game counts
                    if (SceneBuses.Count == 0 || !(SceneBuses[0].Target is EventBus first))
                    {
                        Plugin.Log("[Test] stackfreeall: the first game is gone already");
                        break;
                    }
                    _allDry = a.Length > 1 && a[1] == "dry";
                    var current = Get<EventBus>();
                    var roots = WalkRoots().Select(r => r.Item2).Where(r => r != null)
                        .Concat(Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>()).Append(current).ToList();
                    var start = new WeakReference(first);
                    first = null;
                    new System.Threading.Thread(() =>
                    {
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        var reached = Reach(roots, null);
                        roots.Clear();
                        var own = start.Target is object bus ? Reach(new List<object> { bus }, reached) : new HashSet<object>(new HeapWalk.ByReference());
                        StackScan.SetOwn(own);
                        // BB_ROOTPATHS=1: what reaches the first game's event bus, by kind of root, first
                        if (Environment.GetEnvironmentVariable("BB_ROOTPATHS") == "1" && start.Target is object target)
                        {
                            try { Plugin.Log($"[Test] rootpaths: {RootPaths(target, reached)}"); }
                            catch (Exception e) { Plugin.Log($"[Test] rootpaths failed: {e.ToString().Replace('\n', ' ')}"); }
                            target = null;
                        }
                        reached.Clear();
                        reached.TrimExcess();
                        _allOwn = own;
                        Plugin.Log($"[Test] stackfreeall: the first game's own objects: {own.Count} ({StackScan.OwnCount} by address), worked out in {clock.Elapsed.TotalSeconds:F0} s");
                    }) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
                    break;
                }
                case "stackfree":
                    // Every word on every thread's stack, the main thread's too, whose object leads (BB_SCAN_DEPTH fields,
                    // BB_SCAN_MOST objects on) to the first game scenes marked, zeroed; then, before another frame runs,
                    // full collections and whether that game is alive. A game that goes was held by those words
                    // Done at the start of the next update, before any harness command (see UpdateSingleton). stackfree dry:
                    // the same, the words found but not zeroed, for telling what the zeroing does from what a collection
                    // outside the harness's command does
                    _freePending = true;
                    _freeDry = a.Length > 1 && a[1] == "dry";
                    break;
                case "ecdump":
                {
                    // What the main thread's execution context holds, which every thread and task started from it captures
                    // and keeps for its life: its fields, by type, and the async-local values if any
                    var ec = System.Threading.ExecutionContext.Capture();
                    string fields = ec == null ? "none (its flow suppressed)" : string.Join(", ", ec.GetType()
                        .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                        .Select(f => $"{f.Name}={f.GetValue(ec)?.GetType().Name ?? "null"}"));
                    Plugin.Log($"[Test] ecdump: {fields}");
                    break;
                }
                case "closeserver":
                    // The hosting session ended without leaving the game: its IO closed (the server, its listeners, its
                    // connections and their threads) and a local one in its place, as Cancel in the hosting box does
                    BeaverBuddies.IO.EventIO.Set(new BeaverBuddies.IO.LocalEventIO());
                    Plugin.Log("[Test] closeserver: done");
                    break;
                case "rootscan":
                    // rootscan [zero]: the collector's static roots (the ranges it scans besides stacks and the heap, data
                    // of the program and its libraries) scanned as the stacks are, each object a word points at searched a
                    // few fields on for an earlier game's event bus, each hit named by library and symbol; zero: each hit
                    // written over with zero, then scenes says
                    Plugin.Log($"[Test] rootscan: {ScanStaticRoots(a.Length > 1 && a[1] == "zero")}");
                    break;
                case "threadscan":
                    // threadscan [zero]: every other thread's stack (from its stack pointer up to its base) scanned as
                    // stackscan scans the main thread's, each object it points at searched a few fields on for an earlier
                    // game's event bus, by thread; zero: each word found written over with zero, then scenes says
                    Plugin.Log($"[Test] threadscan: {ScanThreads(a.Length > 1 && a[1] == "zero")}");
                    break;
                case "stackzero":
                    // stackzero frames [dry]: every frame for that many, each word on the main thread's stack that points at an
                    // object leading (a few fields on) to an earlier game's event bus written over with zero (dry: only
                    // counted); then, in the last frame, full collections and which earlier games are alive. Zeroing in the
                    // frame it's found, as the slot it's in changes from frame to frame. It writes into live frames: test
                    // copies only
                    _zeroFrames = I(a[1]);
                    _zeroDry = a.Length > 2 && a[2] == "dry";
                    _zeroed = 0;
                    _zeroRun = 0;
                    ZeroLog.Clear();
                    break;
                case "stackclear":
                    // The words on the main thread's stack that lead to the earliest earlier game (stackscan's walk, run
                    // here on this thread), each written over with zero, up to five; scenes, as a command of its own after,
                    // says whether the game went with them. It writes into frames still live: test copies only
                    Plugin.Log($"[Test] stackclear: {ClearStackHolds()}");
                    break;
                case "cleancheck":
                    // Which earlier games are alive, checked so the check can't keep one itself: at the next update's
                    // start, before any harness command's frame is on the stack, the stack below zeroed, the heap collected
                    // twice, and only then the games' weak references read (scenes reads them before it collects, from
                    // inside its command's frame, which can show a game one collection longer than it's held)
                    _cleanPending = true;
                    break;
                case "logprobe":
                {
                    // Whether a log line leaves Unity's stack constant behind: on a thread of its own, the 16 KB of stack
                    // below a frame zeroed, then a line logged (Plugin.Log, as TimberNet's loops log before they wait), and
                    // that stack read again for words whose lower half is 0x5afe5afe, and for pointers into the heap
                    string result = "no answer";
                    var probe = new System.Threading.Thread(() => { try { result = LogProbe(); } catch (Exception e) { result = "failed: " + e.Message; } }) { IsBackground = true, Name = "BB log probe" };
                    probe.Start();
                    probe.Join(10000);
                    Plugin.Log($"[Test] logprobe: {result}");
                    break;
                }
                case "heaptypes":
                    // The live heap by type, after full collections: what an earlier game kept in part is, when its bus
                    // went but the heap didn't
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Plugin.Log($"[Test] heaptypes: {StackScan.HeapByType(30)}");
                    break;
                case "census":
                {
                    // census mark: a weak reference to each singleton of this game (and its event bus to scenes, as scenes
                    // marks it). census: after full collections, which of them are alive, by type, with a signature of
                    // the set, so a game kept the same way each time shows the same set and one kept by chance doesn't
                    if (a.Length > 1 && a[1] == "mark")
                    {
                        Plugin.Log($"[Test] census mark: {MarkCensus()} singletons");
                        break;
                    }
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    var alive = CensusMarks.Where(m => m.Ref.IsAlive).Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
                    uint signature = 2166136261;
                    foreach (char c in string.Join(",", alive)) signature = (signature ^ c) * 16777619;
                    Plugin.Log($"[Test] census: {alive.Count} of {CensusMarks.Count} singletons of the marked game alive, set {signature:x8}: {string.Join(" ", alive.Take(120))}");
                    break;
                }
                case "sever":
                    // sever [dry]: at the next update's start, every reference field of each singleton census marked
                    // (the lobby's game's, with BB_CENSUS) set to null (dry: counted), then full collections and what of
                    // the game is alive: whether a stale word pointing into a game replaced keeps less once its services
                    // let go of everything, as the mod could have them do after the hop
                    _severPending = true;
                    _severDry = a.Length > 1 && a[1] == "dry";
                    break;
                case "flushpool":
                {
                    // Work on the thread pool's threads, as many items as it may have threads, each a deep recursion over
                    // its own stack, so a pool thread that sat idle since it last ran has its stack written over; then
                    // scenes says whether an earlier game went with that
                    System.Threading.ThreadPool.GetMinThreads(out int min, out _);
                    int items = Math.Max(64, min * 4);
                    using var done = new System.Threading.CountdownEvent(items);
                    for (int i = 0; i < items; i++)
                        System.Threading.ThreadPool.QueueUserWorkItem(_ => { Paint(400); System.Threading.Thread.Sleep(20); done.Signal(); });
                    bool all = done.Wait(30000);
                    Plugin.Log($"[Test] flushpool: {(all ? "done" : "timed out")}, {items} items, min worker threads {min}");
                    break;
                }
                case "flushfinalizer":
                    // The finalizer thread run deep: objects whose finalizers recurse, collected and finalized
                    for (int i = 0; i < 10000; i++) new DeepFinalizer();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Plugin.Log($"[Test] flushfinalizer: done, {DeepFinalizer.Ran} finalizers run");
                    break;
                case "threads":
                {
                    // The process's threads, and the thread pool's in use, from its available against its maximum
                    System.Threading.ThreadPool.GetMaxThreads(out int maxWorkers, out int maxIo);
                    System.Threading.ThreadPool.GetAvailableThreads(out int freeWorkers, out int freeIo);
                    Plugin.Log($"[Test] threads: {System.Diagnostics.Process.GetCurrentProcess().Threads.Count} in the process, pool workers busy {maxWorkers - freeWorkers}, pool I/O busy {maxIo - freeIo}");
                    break;
                }
                case "ordersdrop":
                    // Whether EventOrderFix's table keeps an earlier game alive: its entries for the registries of the earlier
                    // games scenes saw alive taken out (a weak table should let them go with their games anyway), then
                    // scenes says whether those games went
                    Plugin.Log($"[Test] ordersdrop: {DropOrders()} entries of earlier games' registries taken out");
                    break;
                case "cwtcheck":
                {
                    // Whether this runtime's ConditionalWeakTable lets a key go once nothing else holds it, as .NET's does:
                    // keys in a table, keys in a table whose values point back at them, and keys held by nothing, after a
                    // full collection
                    var (inTable, pointingBack, alone) = CwtProbe(1000);
                    // And as BlockLoadRouting's markers are: a handler's delegate the key, its subscriber in the value, and the
                    // delegate in a list the subscriber holds, as an event bus's registry does
                    var looped = CwtLoopProbe(1000);
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    Plugin.Log($"[Test] cwtcheck: alive after a collection: {inTable.Count(w => w.IsAlive)} of 1000 keys in a table, " +
                        $"{pointingBack.Count(w => w.IsAlive)} of 1000 whose values point back, " +
                        $"{looped.Count(w => w.IsAlive)} of 1000 delegate keys whose values reach them through their subscriber, " +
                        $"{alone.Count(w => w.IsAlive)} of 1000 held by nothing");
                    break;
                }
                case "eventorder":
                {
                    // The goods piles' handlers of an entity's deletion, in the order the event bus calls them
                    var order = Get<EventBus>()._subscriptions.Get(typeof(Timberborn.EntitySystem.EntityDeletedEvent))
                        ?.Select(s => s.Subscriber).OfType<Timberborn.RecoveredGoodSystem.RecoveredGoodStackMover>()
                        .Select(m => ReplayEvent.GetEntityID(m)?.Substring(0, 8)) ?? Enumerable.Empty<string>();
                    Plugin.Log($"[Test] eventorder: {string.Join(" ", order)}");
                    break;
                }
                case "loadorder":
                {
                    // For the events the load routers deliver: whether the game's order of their handlers (a Dictionary's)
                    // is still the order they registered in, and where it first isn't. Loads that delete entities free
                    // slots that later handlers take (see EventOrderFix and Performance.LoadEventRouter)
                    var registry = Get<EventBus>()._subscriptions;
                    var parts = new List<string>();
                    foreach (Type type in new[] { typeof(Timberborn.EntitySystem.EntityInitializedEvent), typeof(BlockObjectSetEvent), typeof(BlockObjectUnsetEvent) })
                    {
                        if (!registry._subscriptions.TryGetValue(type, out var actions)) { parts.Add($"{type.Name} none"); continue; }
                        var ordered = Fixes.EventOrderFix.Ordered(registry, type, actions);
                        if (ordered == null) { parts.Add($"{type.Name} unordered"); continue; }
                        var game = actions.Keys.ToList();
                        int at = -1;
                        for (int i = 0; i < Math.Min(game.Count, ordered.Length) && at < 0; i++)
                        {
                            if (!ReferenceEquals(game[i], ordered[i].Subscriber)) at = i;
                        }
                        parts.Add(at < 0 && game.Count == ordered.Length ? $"{type.Name} same ({game.Count})" : $"{type.Name} differs at {at} of {game.Count}");
                    }
                    Plugin.Log($"[Test] loadorder: {string.Join("; ", parts)}");
                    break;
                }
                case "modsetting":
                {
                    // modsetting Name 0|1: one of BeaverBuddies' on/off settings set in this running copy, as the
                    // settings screen does (a preference set from outside only counts at the next start). It's saved
                    // over the player's own, as the screen saves it: only for settings the runner pins
                    // (BB_PINNED_SETTINGS), which it puts back after the run
                    var setting = new object[] { Settings.You, Settings.Multiplayer, Settings.Hosting, Settings.Autosaves, Settings.Developer }
                        .Where(section => section != null)
                        .Select(section => section.GetType().GetField(a[1])?.GetValue(section))
                        .OfType<ModSettings.Core.ModSetting<bool>>().FirstOrDefault() ?? throw new Exception($"no on/off setting {a[1]}");
                    setting.SetValue(a[2] == "1");
                    Plugin.Log($"[Test] modsetting {a[1]} {a[2]}: {setting.Value}");
                    break;
                }
                case "watersource":
                {
                    // watersource list: every water source, its strength and contamination; watersource x y z strength|contamination
                    // value: that box of its panel typed in, as a player in dev mode does
                    if (a[1] == "list")
                    {
                        var sources = Get<Timberborn.EntitySystem.EntityRegistry>().Entities
                            .Select(e => e.GetComponent<Timberborn.WaterSourceSystem.WaterSource>()).Where(w => w)
                            .Select(w => (c: w.GetComponent<BlockObject>().Coordinates, w))
                            .OrderBy(e => e.c.x).ThenBy(e => e.c.y).ThenBy(e => e.c.z)
                            .Select(e => $"({e.c.x},{e.c.y},{e.c.z}) {e.w.SpecifiedStrength:F2} {(e.w.GetComponent<Timberborn.WaterSourceSystem.WaterSourceContamination>()?.Contamination ?? -1):F2}");
                        Plugin.Log($"[Test] watersource list: {string.Join(" ", sources)}");
                        break;
                    }
                    var fragment = Get<Timberborn.WaterSourceSystemUI.WaterSourceFragment>();
                    fragment.ShowFragment(ComponentAt<Timberborn.WaterSourceSystem.WaterSource>(a));
                    var field = fragment._waterSettings[a[4] == "strength" ? 0 : 2]._inputField;
                    field.value = float.Parse(a[5], CultureInfo.InvariantCulture);
                    fragment.ClearFragment();
                    break;
                }
                case "ziplines":
                {
                    // Every zipline tower by where it is: its connections and the towers they go to
                    string At(Timberborn.ZiplineSystem.ZiplineTower t)
                    {
                        var c = t.GetComponent<BlockObject>().Coordinates;
                        return $"({c.x},{c.y},{c.z})";
                    }
                    var towers = Get<Timberborn.ZiplineSystem.ZiplineTowerRegistry>().ZiplineTowers
                        .OrderBy(t => t.GetComponent<BlockObject>().Coordinates.x).ThenBy(t => t.GetComponent<BlockObject>().Coordinates.y)
                        .Select(t => $"{At(t)}:{t.ConnectionTargets.Count}[{string.Join(",", t.ConnectionTargets.Select(At))}]");
                    Plugin.Log($"[Test] ziplines: {string.Join(" ", towers)}");
                    break;
                }
                case "ziplineadd":
                    // ziplineadd x y z: the tower's Add connection button, as its panel has it
                    Get<Timberborn.ZiplineSystemUI.ZiplineConnectionButtonFactory>().AddConnection(ComponentAt<Timberborn.ZiplineSystem.ZiplineTower>(a));
                    break;
                case "ziplinepick":
                {
                    // ziplinepick x y z: a click on the tower with the connection tool, as the tool takes one
                    var tool = Get<Timberborn.ZiplineSystemUI.ZiplineConnectionAddingTool>();
                    var target = ComponentAt<Timberborn.ZiplineSystem.ZiplineTower>(a);
                    string result = Get<Timberborn.ToolSystem.ToolService>().ActiveTool != tool ? "no tool"
                        : !Get<Timberborn.ZiplineSystem.ZiplineConnectionService>().CanBeConnected(tool._currentZiplineTower, target) ? "refused"
                        : "picked";
                    if (result == "picked") tool.Connect(target);
                    Plugin.Log($"[Test] ziplinepick {a[1]} {a[2]} {a[3]}: {result}");
                    break;
                }
                case "ziplinetool":
                {
                    // Whether the connection tool is up, and which tower it connects from
                    var tool = Get<Timberborn.ZiplineSystemUI.ZiplineConnectionAddingTool>();
                    var from = tool._currentZiplineTower;
                    var c = from ? from.GetComponent<BlockObject>().Coordinates : default;
                    Plugin.Log($"[Test] ziplinetool: {(Get<Timberborn.ToolSystem.ToolService>().ActiveTool == tool && from ? $"from ({c.x},{c.y},{c.z})" : "off")}");
                    break;
                }
                case "ziplineconnect":
                {
                    // ziplineconnect x y z x2 y2 z2: a connection from one tower to another sent as a player's action
                    // as is, not through the tool
                    var from = ComponentAt<Timberborn.ZiplineSystem.ZiplineTower>(a);
                    var to = ComponentAt<Timberborn.ZiplineSystem.ZiplineTower>(new[] { a[0], a[4], a[5], a[6] });
                    Record(new ZiplineConnectionChangedEvent
                    {
                        currentTowerEntityID = ReplayEvent.GetEntityID(from),
                        otherTowerEntityID = ReplayEvent.GetEntityID(to),
                        add = true,
                    });
                    break;
                }
                case "defaulttool":
                    // The build tool put away, as a player's right click does: its previews go
                    Get<Timberborn.ToolSystem.ToolService>().SwitchToDefaultTool();
                    break;
                case "districts":
                {
                    // The district centers each district map has: the one the game plays by, the instant one, and the
                    // preview one the building tool checks a new district center or road against
                    Plugin.Log($"[Test] districts: {DistrictCenters()}");
                    break;
                }
                case "hastool":
                {
                    // Whether the toolbar has a build tool for a template, without opening it: a linked
                    // building's tool (a District Crossing's) previews both halves, which "tool" can't give it
                    bool has = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.BlockObjectTools.BlockObjectTool>()
                        .Any(t => t.Template.GetSpec<Timberborn.TemplateSystem.TemplateSpec>().TemplateName == a[1]);
                    Plugin.Log($"[Test] Has tool {a[1]}: {has}");
                    break;
                }
                case "traderule":
                {
                    // traderule X Y Z GOOD Off|Buy|Sell VALUE LIMIT: sets a trading post half's rule, as the Trades tab does
                    var half = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Trading.DistrictTrade>()).FirstOrDefault(t => t) ?? throw new Exception("no trading post there");
                    var mode = (Trading.TradeMode)Enum.Parse(typeof(Trading.TradeMode), a[5]);
                    half.SendRule(a[4], (int)mode, I(a[6]), I(a[7]));
                    Plugin.Log($"[Test] Trade rule {a[4]} {mode} {a[6]} {a[7]} at {a[1]} {a[2]} {a[3]}");
                    break;
                }
                case "tradetab":
                {
                    // tradetab X Y Z: the Trade tab opened on the trade post there, either mod's, as its panel's button does
                    var post = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))).FirstOrDefault(o => o) ?? throw new Exception("nothing there");
                    Trading.TradeHub.Open(post);
                    break;
                }
                case "beavers":
                {
                    // beavers N X Y Z: N adults at the door of the District Center of the building there
                    var at = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[2]), I(a[3]), I(a[4]))).FirstOrDefault(o => o) ?? throw new Exception("nothing there");
                    var center = at.GetComponent<Timberborn.GameDistricts.DistrictCenter>() ?? at.GetComponent<Timberborn.GameDistricts.DistrictBuilding>()?.District
                        ?? throw new Exception("no district there");
                    Vector3 door = Timberborn.Coordinates.CoordinateSystem.GridToWorldCentered(center.GetComponent<BlockObject>().PositionedEntrance.Coordinates);
                    for (int i = 0; i < I(a[1]); i++) Get<Timberborn.Beavers.BeaverFactory>().CreateAdult(door, 0.3f);
                    Plugin.Log($"[Test] {a[1]} beavers at {center.DistrictName}");
                    break;
                }
                case "tradestate":
                {
                    // tradestate X Y Z: a trading post half's district, rules and stock, and its other half's
                    var half = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Trading.DistrictTrade>()).FirstOrDefault(t => t) ?? throw new Exception("no trading post there");
                    foreach (var h in new[] { half, half.Linked }.Where(h => h))
                    {
                        string rules = string.Join(",", h.Rules.Select(r => $"{r.Key}:{r.Value.Mode}:{r.Value.Value}:{r.Value.Limit}"));
                        string stock = h.Inventory == null ? "" : string.Join(",", h.Inventory.Stock.Select(g => $"{g.GoodId}:{g.Amount}"));
                        Plugin.Log($"[Test] Trading post half {h.Side} district={h.District?.DistrictName} owner={h.Owner} finished={h.Finished} rules=[{rules}] stock=[{stock}]");
                    }
                    break;
                }
                case "plantables":
                {
                    // The crops and trees this player's planting tools offer
                    var names = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.PlantingUI.PlantingTool>()
                        .Select(t => t.PlantableSpec.GetSpec<Timberborn.TemplateSystem.TemplateSpec>().TemplateName);
                    Plugin.Log($"[Test] Plantables: {string.Join(", ", names)}");
                    break;
                }
                case "plantpreview":
                {
                    // Hovering each planting button, as a player does: the tool becomes the temporary one and
                    // its description builds a preview plant, which wakes up without an entity
                    var tools = Get<Timberborn.ToolSystem.ToolService>();
                    var planting = Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.PlantingUI.PlantingTool>().ToList();
                    foreach (var tool in planting) tools.SetTemporaryTool(tool);
                    Plugin.Log($"[Test] Planting previews: {planting.Count}");
                    break;
                }
                case "toolstate":
                {
                    // What the active build tool shows now, frames after it was moved
                    if (Get<Timberborn.ToolSystem.ToolService>().ActiveTool is not Timberborn.BlockObjectTools.BlockObjectTool tool) { Plugin.Log("[Test] No build tool"); break; }
                    var validator = Get<BlockValidator>();
                    foreach (var preview in tool._previewPlacer.Previews)
                    {
                        if (!preview.GameObject.activeSelf) continue;
                        var bad = new List<string>();
                        foreach (Block b in preview.BlockObject.PositionedBlocks.GetAllBlocks())
                        {
                            var at = Replay.GetSingleton<IBlockService>().GetObjectsAt(b.Coordinates).Select(o => $"{o.GameObject.name}{(o.IsPreview ? "(preview)" : "")}");
                            bad.Add($"{b.Coordinates} {b.Occupation} object:{validator.BlockConflictsWithExistingObject(b)} [{string.Join(",", at)}]");
                        }
                        var shown = preview.GameObject.GetComponentsInChildren<MeshRenderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy)
                            .SelectMany(r => r.sharedMaterials).Where(m => m && m.HasProperty("_EmissionColor")).Select(m => m.GetColor("_EmissionColor")).Distinct().ToList();
                        var wanted = preview.GetComponent<Timberborn.SelectionSystem.HighlightableObject>()?._primaryColors.Select(c => c.Color).ToList();
                        if (a.Contains("materials"))
                        {
                            foreach (var r in preview.GameObject.GetComponentsInChildren<Renderer>(true))
                            {
                                var behaviours = r.GetComponentsInParent<MonoBehaviour>(true).Select(m => m.GetType().FullName).Where(n => !n.StartsWith("Timberborn.") && !n.StartsWith("Unity")).Distinct();
                                Plugin.Log($"[Test]   {r.name} enabled={r.enabled} mats=[{string.Join(", ", r.sharedMaterials.Select(m => m ? $"{m.name} {(m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor").ToString() : "-")}" : "null"))}] mods=[{string.Join(",", behaviours)}]");
                            }
                            Plugin.Log($"[Test]   components: {string.Join(", ", preview.AllComponents.Select(c => c.GetType().FullName).Where(n => !n.StartsWith("Timberborn.")))}");
                        }
                        Plugin.Log($"[Test] Tool now {preview.GameObject.name} at {preview.BlockObject.Coordinates} buildable={preview.PreviewState.IsBuildable} valid={preview.BlockObject.IsValid()} highlight=[{string.Join(",", wanted ?? new List<Color>())}] drawn=[{string.Join(",", shown)}]");
                    }
                    break;
                }
                case "devmode":
                    // Dev mode on, as its key turns it on: its tools in the toolbar
                    Get<Timberborn.Debugging.DevModeManager>().Enable();
                    Plugin.Log($"[Test] Dev mode {Get<Timberborn.Debugging.DevModeManager>().Enabled}");
                    break;
                case "mousebutton":
                {
                    // mousebutton down|up: the game's left mouse button, as a player presses it, at
                    // where "mouse" put the pointer
                    var mouse = UnityEngine.InputSystem.Mouse.current;
                    var state = new UnityEngine.InputSystem.LowLevel.MouseState { position = mouse.position.ReadValue() }
                        .WithButton(UnityEngine.InputSystem.LowLevel.MouseButton.Left, a[1] == "down");
                    UnityEngine.InputSystem.LowLevel.InputState.Change(mouse, state);
                    Plugin.Log($"[Test] Mouse button {a[1]}");
                    break;
                }
                case "mouse":
                {
                    // The game's mouse at a screen point (pixels, from the top left like a screenshot),
                    // without moving the real cursor
                    var mouse = UnityEngine.InputSystem.Mouse.current;
                    var at = new Vector2(float.Parse(a[1], CultureInfo.InvariantCulture), Screen.height - float.Parse(a[2], CultureInfo.InvariantCulture));
                    UnityEngine.InputSystem.LowLevel.InputState.Change(mouse.position, at);
                    Plugin.Log($"[Test] Mouse at {at} of {Screen.width}x{Screen.height}");
                    break;
                }
                case "finish":
                    // Finishes the site there, as its builders would: on every machine, so they stay in step
                    Record(new HarnessEvent() { command = string.Join(" ", a) });
                    break;
                case "detonate":
                {
                    // Lights the dynamite there, as its panel's button does
                    var dynamite = Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.Explosions.Dynamite>()).FirstOrDefault(d => d) ?? throw new Exception("no dynamite there");
                    if (IO.EventIO.IsNull) dynamite.Trigger();
                    else Record(new Events.DynamiteTriggeredEvent() { entityID = ReplayEvent.GetEntityID(dynamite) });
                    Plugin.Log($"[Test] Detonating {dynamite.GameObject.name}");
                    break;
                }
                case "lever":
                {
                    // lever x y z spring [off] | press | release | hold n | http on|off | tickpin: the lever there, as its
                    // panel's spring-return toggle and button do (hold: pressed, and let go of n ticks later), or as the
                    // HTTP API's switch-on and switch-off do, on the next frame after a request; tickpin pins or unpins it
                    // from inside the next tick, as game logic would, to trip the tick guard (see LeverWatch)
                    var lever = LeverAt(a);
                    switch (a[4])
                    {
                        case "spring": lever.SetSpringReturn(a.Length < 6 || a[5] != "off"); break;
                        case "press": lever.Press(); break;
                        case "release": lever.Release(); break;
                        case "hold": LeverWatch.Hold(lever, I(a[5])); break;
                        case "http":
                            (lever.GetComponent<Timberborn.HttpApiSystem.HttpLever>() ?? throw new Exception("not an HTTP lever")).SetState(a[5] == "on");
                            break;
                        case "tickpin": LeverWatch.PinInTick(lever); break;
                        case "httpcolor":
                            // httpcolor RRGGBB: an HTTP lever's color, as the HTTP API's color command sets it
                            (lever.GetComponent<Timberborn.HttpApiSystem.HttpLever>() ?? throw new Exception("not an HTTP lever")).SetColor(HexColor(a[5]));
                            break;
                        default: throw new Exception("spring, press, release, hold, http, tickpin or httpcolor?");
                    }
                    break;
                }
                case "rename":
                    // rename x y z text: what's there renamed as its name box does on OK, "_" for a space, so a name
                    // can start or end with one
                    Timberborn.EntityNamingUI.EntityNameDialog.SetEntityName(a[4].Replace('_', ' '), ComponentAt<Timberborn.EntityNaming.NamedEntity>(a));
                    break;
                case "name":
                    // name x y z: what's there is called, quoted so spaces show
                    Plugin.Log($"[Test] Name at {a[1]} {a[2]} {a[3]}: '{ComponentAt<Timberborn.EntityNaming.NamedEntity>(a).EntityName}'");
                    break;
                case "decaltools":
                    // The toolbar's buildings with an image to pick, its category, and whether beavers going in take it as
                    // their tail
                    foreach (var tool in Get<Timberborn.ToolButtonSystem.ToolButtonService>().ToolButtons.Select(b => b.Tool)
                        .OfType<Timberborn.BlockObjectTools.BlockObjectTool>())
                    {
                        var decals = tool.Template.GetSpec<Timberborn.DecalSystem.DecalSupplierSpec>();
                        if (decals == null) continue;
                        bool tails = tool.Template.HasSpec<Timberborn.TailDecalSystem.EnterableTailDecalApplierSpec>();
                        Plugin.Log($"[Test] Decal tool {tool.Template.GetSpec<Timberborn.TemplateSystem.TemplateSpec>().TemplateName} category {decals.Category} tails {tails}");
                    }
                    break;
                case "decalpick":
                {
                    // decalpick x y z category id: that image picked for what's there, through the picker's own image
                    // button's click, as a player's click does (see Events.CosmeticEvents)
                    var button = (Timberborn.DecalSystemUI.DecalButton)System.Runtime.Serialization.FormatterServices
                        .GetUninitializedObject(typeof(Timberborn.DecalSystemUI.DecalButton));
                    button._decalSupplier = ComponentAt<Timberborn.DecalSystem.DecalSupplier>(a);
                    // Read-only, given in its constructor
                    typeof(Timberborn.DecalSystemUI.DecalButton).GetField("_decal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .SetValue(button, new Timberborn.DecalSystem.Decal(a[5], a[4]));
                    (Events.DecalButtonClickPatcher.Handler ?? throw new Exception("no image button click")).Invoke(button, new object[] { null });
                    break;
                }
                case "decal":
                {
                    // decal x y z: the image what's there has, as its name (the same on every machine), whether it's
                    // flipped, and the image this machine shows for it (the default, without its file)
                    var supplier = ComponentAt<Timberborn.DecalSystem.DecalSupplier>(a);
                    var decal = supplier.ActiveDecal;
                    var shown = Get<Timberborn.DecalSystem.IDecalService>().GetDecalTexture(decal);
                    bool flipped = supplier.GetComponent<Timberborn.DecalSystem.FlippableDecal>()?.IsFlipped ?? false;
                    Plugin.Log($"[Test] Decal at {a[1]} {a[2]} {a[3]}: {decal.Category}/{decal.Id}, flipped {flipped}, shows {(shown ? shown.name : "nothing")}");
                    break;
                }
                case "flip":
                    // flip x y z on|off: its image flipped or not, as its panel's toggle does
                    ComponentAt<Timberborn.DecalSystem.FlippableDecal>(a).SetFlip(a[4] == "on");
                    break;
                case "decalrefresh":
                    // decalrefresh category: that category's custom images read again, as the picker's Refresh does
                    Get<Timberborn.DecalSystem.IDecalService>().ReloadCustomDecals(a[1]);
                    break;
                case "decals":
                    // decals category: the images this machine has to pick from in it, the default first
                    Plugin.Log($"[Test] Decals {a[1]}: {string.Join("|", Get<Timberborn.DecalSystem.IDecalService>().GetDecals(a[1]).Select(d => d.Id))}");
                    break;
                case "sounds":
                {
                    // The sounds this machine has for speakers, the default first
                    var sounds = Get<Timberborn.AutomationBuildings.SpeakerSoundService>();
                    Plugin.Log($"[Test] Sounds: built-in {string.Join("|", sounds.BuiltInSounds)}; custom {string.Join("|", sounds.CustomSounds)}");
                    break;
                }
                case "lightcolor":
                case "lightpreset":
                {
                    // lightcolor x y z RRGGBB: typed into the color field of its light's panel; lightpreset: one of the
                    // panel's preset colors picked, as a player does (see Events.CosmeticEvents)
                    var fragment = Get<Timberborn.IlluminationUI.CustomizableIlluminatorFragment>();
                    fragment.ShowFragment(ComponentAt<Timberborn.Illumination.CustomizableIlluminator>(a));
                    if (a[0] == "lightpreset") fragment.SetCustomColorToPreset(HexColor(a[4]));
                    else
                    {
                        using var typed = UnityEngine.UIElements.ChangeEvent<string>.GetPooled("", a[4]);
                        fragment.OnRgbValueChanged(typed);
                    }
                    fragment.ClearFragment();
                    break;
                }
                case "lightcustomize":
                {
                    // lightcustomize x y z: its light's Customize toggle clicked
                    var fragment = Get<Timberborn.IlluminationUI.CustomizeIlluminationFragment>();
                    fragment.ShowFragment(ComponentAt<Timberborn.Illumination.CustomizableIlluminator>(a));
                    fragment.OnClicked(null);
                    fragment.ClearFragment();
                    break;
                }
                case "light":
                {
                    // light x y z: whether its light is customized, and its custom color
                    var light = ComponentAt<Timberborn.Illumination.CustomizableIlluminator>(a);
                    Plugin.Log($"[Test] Light at {a[1]} {a[2]} {a[3]}: customized {light.IsCustomized}, color {(light._customColor is Color c ? ColorUtility.ToHtmlStringRGB(c) : "none")}");
                    break;
                }
                case "speaker":
                {
                    // speaker x y z [sound]: its sound picked as its panel's list does ("_" for a space), or logged: the
                    // name it keeps (the same on every machine) and the sound this machine plays for it
                    var speaker = ComponentAt<Timberborn.AutomationBuildings.Speaker>(a);
                    if (a.Length > 4) speaker.SetSoundId(a[4].Replace('_', ' '));
                    else Plugin.Log($"[Test] Speaker at {a[1]} {a[2]} {a[3]}: '{speaker.SoundId}', plays '{Cosmetics.CustomFileNames.Playable(speaker._speakerSoundService, speaker.SoundId)}'");
                    break;
                }
                case "soundrefresh":
                    // The custom sounds read again, as a speaker's Refresh does
                    Get<Timberborn.AutomationBuildings.SpeakerSoundService>().ReloadCustomSounds();
                    break;
                case "compat":
                    // What a guest's hello and presence say of its build, for a fake player (Tools/FakePlayer) to say the same
                    Plugin.Log($"[Test] compat {BuildIdentity.CompatValue} {BuildIdentity.Describe}");
                    break;
                case "leverwatch":
                    // leverwatch x y z ticks label: logs the lever there each automation tick (see LeverWatch)
                    LeverWatch.Watch(LeverAt(a), I(a[4]), a[5]);
                    break;
                case "materials":
                {
                    // What a building draws with: each visible renderer's materials, gray or not
                    foreach (BlockObject o in Replay.GetSingleton<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))).Distinct())
                    {
                        Plugin.Log($"[Test] {o.GameObject.name} finished={o.IsFinished}");
                        foreach (var r in o.GameObject.GetComponentsInChildren<MeshRenderer>())
                        {
                            if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
                            Plugin.Log($"[Test]   {r.name}: {string.Join(", ", r.sharedMaterials.Where(m => m).Select(m => $"{m.name} gray={(m.HasProperty("_Grayscale") ? m.GetFloat("_Grayscale") : -1)}"))}");
                        }
                    }
                    break;
                }
                case "desync":
                {
                    // desync [traced]: this copy desyncs, as a failed check would make it; traced, with logging on
                    if (a.Length > 1 && a[1] == "traced") Settings.TemporarilyDebug = true;
                    Get<ReplayService>().HandleDesync();
                    break;
                }
                case "rehost":
                    // Saves the game and hosts it again, as reopening a saved game does
                    Get<RehostingService>().RehostGame();
                    break;
                case "join":
                    // Joins a host as a player coming back to a saved game: no match pick
                    (_clientConnectionService ?? throw new Exception("not at the main menu")).TryToConnect(a.Length > 1 ? a[1] : "127.0.0.1");
                    break;
                case "avatars":
                {
                    // The portrait each district's beavers show
                    var seen = new HashSet<string>();
                    foreach (var entity in Get<Timberborn.EntitySystem.EntityRegistry>().Entities)
                    {
                        var badge = entity ? entity.GetComponent<Timberborn.BeaversUI.BeaverEntityBadge>() : null;
                        if (badge == null) continue;
                        string district = badge.GetComponent<Timberborn.GameDistricts.Citizen>()?.AssignedDistrict?.DistrictName ?? "none";
                        string line = $"{district}: {badge.GetEntityAvatar()?.name}";
                        if (seen.Add(line)) Plugin.Log($"[Test] Avatar {line}");
                    }
                    break;
                }
                case "check":
                {
                    foreach (BlockObject o in Replay.GetSingleton<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))))
                    {
                        Plugin.Log($"[Test] {o.GameObject.name} {ReplayEvent.GetEntityID(o)} finished: {o.IsFinished}");
                    }
                    break;
                }
                case "water":
                {
                    // Water at least half a block deep around x y, within r
                    var map = Replay.GetSingleton<Timberborn.WaterSystem.ThreadSafeWaterMap>();
                    int x0 = I(a[1]), y0 = I(a[2]), r = I(a[3]);
                    var found = new List<string>();
                    for (int x = x0 - r; x <= x0 + r; x++)
                    for (int y = y0 - r; y <= y0 + r; y++)
                    {
                        if (x < 0 || y < 0) continue;
                        int index = map._mapIndexService.CellToIndex(new Vector2Int(x, y));
                        if (index < 0 || index >= map._mapIndexService.MaxIndex) continue;
                        for (int z = 0; z < map._threadSafeColumnCounts[index]; z++)
                        {
                            var column = map._threadSafeWaterColumns[index + z * map._mapIndexService.MaxIndex];
                            if (column.WaterDepth >= 0.5f) found.Add($"{x},{y},{column.Floor} depth {column.WaterDepth:0.0}");
                        }
                    }
                    Plugin.Log($"[Test] Water: {string.Join("; ", found)}");
                    break;
                }
                case "inspect":
                {
                    // What clicking there could hit: each object's children, their colliders and layers
                    foreach (BlockObject o in Replay.GetSingleton<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))))
                    {
                        var lines = new List<string>();
                        foreach (Transform t in o.GameObject.GetComponentsInChildren<Transform>(true))
                        {
                            string colliders = string.Join(",", t.GetComponents<Collider>().Select(c => $"{c.GetType().Name}{(c.enabled ? "" : "(off)")} {c.bounds.size}"));
                            lines.Add($"  {t.name} active={t.gameObject.activeInHierarchy} layer={LayerMask.LayerToName(t.gameObject.layer)} {colliders}");
                        }
                        bool selectable = o.GetComponent<Timberborn.SelectionSystem.SelectableObject>() != null;
                        Plugin.Log($"[Test] {o.GameObject.name} finished={o.IsFinished} selectable={selectable}\n{string.Join("\n", lines)}");
                    }
                    break;
                }
                case "pick":
                {
                    // A click straight down on the tile, as the game raycasts one
                    var at = new Vector3(I(a[1]) + 0.5f, I(a[2]) + 0.5f, I(a[3]) + 0.5f);
                    Vector3 from = CoordinateSystem.GridToWorld(at + new Vector3(0.2f, 0.3f, 8));
                    var ray = new Ray(from, CoordinateSystem.GridToWorld(at) - from);
                    bool any = Physics.Raycast(ray, out RaycastHit raw);
                    Timberborn.SelectionSystem.SelectableObject selectable = null;
                    bool hit = any && new Timberborn.SelectionSystem.SelectableObjectRetriever().TryGetSelectableObject(raw.collider.gameObject, out selectable);
                    Plugin.Log($"[Test] Pick: physics {(any ? raw.collider.name + " at " + raw.distance.ToString("0.00") : "nothing")}, selectable {(hit ? selectable.GameObject.name : "none")}");
                    if (hit)
                    {
                        var selection = Replay.GetSingleton<Timberborn.SelectionSystem.EntitySelectionService>();
                        selection.Select(selectable);
                        Plugin.Log($"[Test] Selected: {(selection.SelectedObject ? selection.SelectedObject.GameObject.name : "nothing")}");
                    }
                    break;
                }
                case "te":
                    // Asks Timber Empires' harness probe on this copy only
                    Plugin.Log($"[Test] te {string.Join(" ", a.Skip(1))}: {Probe(a.Skip(1).ToArray())}");
                    break;
                case "until":
                    SetUntil(a);
                    break;
                case "play":
                    // The speed buttons, as a player presses them (the speed command sends the event itself)
                    Get<Timberborn.TimeSystem.SpeedManager>().ChangeSpeed(float.Parse(a[1], CultureInfo.InvariantCulture));
                    break;
                case "speedkey":
                    // What the speed keys do (0 pauses or resumes, like the pause key)
                    SpeedPanel().SetSpeed(float.Parse(a[1], CultureInfo.InvariantCulture));
                    break;
                case "tickonce":
                    // What the tick once key does
                    SpeedPanel().PauseOrTickOnce();
                    break;
                case "save":
                    // A save of the match, as the Save game screen makes one
                    Get<Timberborn.GameSaveRuntimeSystem.GameSaver>().QueueSaveSkippingNameValidation(
                        new Timberborn.GameSaveRepositorySystem.SaveReference("Test save " + DateTime.Now.ToString("HH'h'mm'm'ss", CultureInfo.InvariantCulture),
                            Get<Timberborn.SettlementNameSystem.SettlementReferenceService>().SettlementReference), () => Plugin.Log("[Test] saved"));
                    break;
                case "exitmenu":
                    // Exit to main menu, with the exit save it makes; exitmenu nosave skips it
                    if (a.Length > 1 && a[1] == "nosave") Get<Timberborn.MainMenuSceneLoading.MainMenuSceneLoader>().OpenMainMenu();
                    else Get<Timberborn.MainMenuSceneLoading.MainMenuSceneLoader>().SaveAndOpenMainMenu();
                    break;
                case "menu":
                    // The game menu, as Escape opens it
                    Get<Timberborn.Options.IOptionsBox>().Show();
                    break;
                case "modsettings":
                {
                    // modsettings ModId: that mod's box of settings, as its button in the mod manager opens it
                    var type = AppDomain.CurrentDomain.GetAssemblies().Select(x => x.GetType("ModSettings.CoreUI.ModSettingsBox")).FirstOrDefault(t => t != null) ?? throw new Exception("no ModSettings");
                    object box = _container.GetInstance(type);
                    var mod = Get<Timberborn.Modding.ModRepository>().Mods.First(m => m.Manifest.Id == a[1]);
                    type.GetMethod("Open").Invoke(box, new object[] { mod });
                    break;
                }
                case "escape":
                    // Escape on whatever's on top, as the player's key does
                    _panelStack.ProcessUICancel();
                    break;
                case "toppanel":
                {
                    // What's on top, how many panels are up, and its buttons by name
                    var top = _panelStack._stack.Count > 0 ? _panelStack._stack.Peek().PanelController : null;
                    var buttons = top == null ? "" : string.Join(" ", UnityEngine.UIElements.UQueryExtensions.Query<UnityEngine.UIElements.Button>(top.GetPanel()).ToList().Select(b => b.name));
                    Plugin.Log($"[Test] toppanel: {top?.GetType().Name ?? "none"} of {_panelStack._stack.Count}; buttons {buttons}");
                    break;
                }
                case "dismiss":
                    // Presses OK on every dialog showing, as a player would
                    for (int i = 0; i < 5 && _panelStack._stack.Count > 0 && _panelStack._stack.Peek().PanelController is DialogBox box; i++)
                    {
                        box.OnUIConfirmed();
                    }
                    break;
                case "chaos":
                    Chaos.Start(a);
                    break;
                case "noresync":
                    HarnessFlags.NoResync = a.Length < 2 || a[1] != "off";
                    break;
                case "orders":
                {
                    // How many different instantiation orders the entities got: all the same would break every tie
                    var all = Get<Timberborn.EntitySystem.EntityRegistry>().Entities.Where(e => e)
                        .Select(e => e.GetComponent<Timberborn.TemplateSystem.InstantiatedTemplate>()).Where(t => t).Select(t => t.InstantiationOrder).ToList();
                    Plugin.Log($"[Test] orders: {all.Count} entities, {all.Distinct().Count()} distinct, {all.Count(o => o == 0)} zero; first {string.Join(",", all.Take(6))}");
                    break;
                }
                case "daytime":
                {
                    // The day clock exactly, for comparing two copies at the same tick
                    var cycle = Get<Timberborn.TimeSystem.IDayNightCycle>() as Timberborn.TimeSystem.DayNightCycle;
                    Plugin.Log($"[Test] daytime: day {cycle.DayNumber}, ticks today {cycle._ticksPassedToday}, partial {cycle.PartialDayNumber:R}, progress {cycle.DayProgress:R}, tick {SingletonManager.GetSingleton<ReplayService>()?.TicksSinceLoad}");
                    break;
                }
                case "has":
                {
                    // has id: whether the entity is there, and how it looks to the block service
                    var registry = Get<Timberborn.EntitySystem.EntityRegistry>();
                    var entity = registry.Entities.FirstOrDefault(e => e && e.EntityId.ToString() == a[1]);
                    string where = "";
                    if (entity)
                    {
                        var block = entity.GetComponent<BlockObject>();
                        where = block ? $" at {block.Coordinates}" : "";
                    }
                    Plugin.Log($"[Test] has {a[1]}: {(entity ? "yes" : "no")}{where}");
                    break;
                }
                case "cutouts":
                {
                    // cutouts [x y z]: how many cells of ground are hidden (where a building sinks in, an Agora's
                    // middle), how many of those the building previews hide, how many tiles the previews keep water
                    // pumps' pipes from being drawn through, and whether the ground at x y z is hidden
                    var terrain = Get<Timberborn.TerrainSystem.ITerrainService>();
                    Vector3Int size = terrain.Size;
                    int hidden = 0;
                    for (int z = 0; z < size.z; z++)
                        for (int y = 0; y < size.y; y++)
                            for (int x = 0; x < size.x; x++)
                                if (terrain.CellIsCutout(new Vector3Int(x, y, z))) hidden++;
                    int byPreviews = Get<Timberborn.BlockObjectTools.PreviewTerrainCutoutService>()._cutoutTiles.Count;
                    int pipeTiles = Get<Timberborn.WaterBuildings.PreviewWaterInputPipeBlockerService>()._blockedTiles.Count;
                    string at = a.Length > 3 ? $", {(terrain.CellIsCutout(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))) ? "hidden" : "shown")} there" : "";
                    Plugin.Log($"[Test] {string.Join(" ", a.Take(a.Length > 3 ? 4 : 1))}: {hidden} hidden, {byPreviews} by previews, {pipeTiles} pipe tiles held{at}");
                    break;
                }
                case "canplace":
                {
                    // canplace Name x y z [rotation]: only asks, as the building tool's preview does
                    Orientation orientation = a.Length > 5 ? a[5] switch { "90" => Orientation.Cw90, "180" => Orientation.Cw180, "270" => Orientation.Cw270, _ => Orientation.Cw0 } : Orientation.Cw0;
                    Plugin.Log($"[Test] canplace {a[1]} {a[2]} {a[3]} {a[4]}: {CanPlace(a[1], new Vector3Int(I(a[2]), I(a[3]), I(a[4])), orientation)}");
                    break;
                }
                case "dumpentities":
                {
                    // dumpentities path: every entity, one line each in id order, to compare two copies
                    var lines = Get<Timberborn.EntitySystem.EntityRegistry>().Entities
                        .Where(e => e)
                        .Select(e =>
                        {
                            var block = e.GetComponent<BlockObject>();
                            string at = block ? $"{block.Coordinates}{(block.IsFinished ? " finished" : "")}" : e.Transform ? $"{e.Transform.position:F2}" : "";
                            return $"{e.EntityId} {e.GameObject.name} {at}";
                        })
                        .OrderBy(l => l, StringComparer.Ordinal);
                    File.WriteAllLines(a[1], lines);
                    Plugin.Log($"[Test] Dumped the entities to {a[1]}");
                    break;
                }
                case "speed":
                    // A game alone (a scenario played on one copy) has no events to send: its own speed control
                    if (SingletonManager.GetSingleton<ReplayService>() == null)
                        Get<Timberborn.TimeSystem.SpeedManager>().ChangeSpeed(float.Parse(a[1], CultureInfo.InvariantCulture));
                    else Record(new SpeedSetEvent() { speed = float.Parse(a[1], CultureInfo.InvariantCulture) });
                    break;
                default:
                    throw new Exception("unknown command");
            }
        }

        // A game singleton, in a multiplayer game or alone
        // Bound only as a dev module, so found among the input's listeners
        private Timberborn.TimeSystemUI.SpeedControlPanel SpeedPanel() =>
            Get<Timberborn.InputSystem.InputService>()._inputProcessors.OfType<Timberborn.TimeSystemUI.SpeedControlPanel>().FirstOrDefault()
            ?? throw new Exception("no speed panel");

        private Timberborn.AutomationBuildings.Lever LeverAt(string[] a) =>
            Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                .Select(o => o.GetComponent<Timberborn.AutomationBuildings.Lever>()).FirstOrDefault(l => l) ?? throw new Exception("no lever there");

        // What's at x y z (a[1..3]) that has one
        private T ComponentAt<T>(string[] a) where T : Timberborn.BaseComponentSystem.BaseComponent =>
            Get<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                .Select(o => o.GetComponent<T>()).FirstOrDefault(c => c) ?? throw new Exception($"no {typeof(T).Name} there");

        // The natural resources the demolish resources tool can mark (buildings too have Demolishable), row by row
        private IEnumerable<BlockObject> Demolishables() =>
            Get<Timberborn.EntitySystem.EntityRegistry>().Entities.Where(e => e)
                .Select(e => e.GetComponent<BlockObject>())
                .Where(b => b && b.GetComponent<Timberborn.Demolishing.Demolishable>() != null && b.GetComponent<BuildingSpec>() == null)
                .OrderBy(b => b.Coordinates.y).ThenBy(b => b.Coordinates.x).ThenBy(b => b.Coordinates.z);

        // Whether it's in the rectangle x0 y0 x1 y1 (a[1..4]), at any height
        private static bool InRectangle(BlockObject b, string[] a) =>
            b.Coordinates.x >= I(a[1]) && b.Coordinates.x <= I(a[3]) && b.Coordinates.y >= I(a[2]) && b.Coordinates.y <= I(a[4]);

        // A drag's corner, on the ground there
        private Vector3Int Corner(string x, string y) => new Vector3Int(I(x), I(y), GroundAt(I(x), I(y)));

        private static Color HexColor(string hex) =>
            ColorUtility.TryParseHtmlString("#" + hex, out Color color) ? color : throw new Exception($"not a color: {hex}");

        // Whether the player could place the building there now
        internal bool CanPlace(string prefab, Vector3Int at, Orientation orientation) =>
            new BuildingPlacedEvent().CanPlace(Replay, prefab, new Placement(at, orientation, FlipMode.Unflipped), Players.PlayerIdentity.LocalID);

        // The height of the ground at a tile, for placing something on it
        internal int GroundAt(int x, int y)
        {
            var terrain = Get<Timberborn.TerrainSystem.ITerrainService>();
            return terrain.GetTerrainHeightBelow(terrain.Clamp(new Vector3Int(x, y, 999)));
        }

        // The roots of a walk of the heap, read on the main thread: off it, a static constructor that calls Unity hangs.
        // Every static field of every assembly (but Unity's types with a static constructor, which some crash), and the
        // live behaviours and scriptable objects Unity holds
        private static List<(string, object)> WalkRoots()
        {
            var roots = new List<(string, object)>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                bool unity = assembly.GetName().Name.StartsWith("Unity");
                Type[] types;
                try { types = assembly.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var type in types)
                {
                    // Unity's types with a static constructor only if they're among those every game has already set up
                    if (type.ContainsGenericParameters || (unity && type.TypeInitializer != null && !UnityStatics.Contains(type.FullName)) || type == typeof(TestHarness)) continue;
                    System.Reflection.FieldInfo[] fields;
                    try { fields = type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); } catch { continue; }
                    foreach (var field in fields)
                    {
                        if (field.FieldType.IsPrimitive || field.IsLiteral) continue;
                        try { roots.Add(($"{type.FullName}.{field.Name}", field.GetValue(null))); } catch { }
                    }
                }
            }
            foreach (var live in UnityEngine.Resources.FindObjectsOfTypeAll<MonoBehaviour>().Cast<UnityEngine.Object>().Concat(UnityEngine.Resources.FindObjectsOfTypeAll<ScriptableObject>()))
            {
                string name;
                try { name = live is Component c ? c.gameObject.name : live.name; } catch { name = "?"; }
                roots.Add(($"(live {live.GetType().FullName} on {name})", live));
            }
            // What Unity holds from native code or the main thread keeps, which no field leads to: the main thread's
            // queue of posted continuations, and every coroutine started since the copy began that's still alive
            roots.Add(("(the main thread's SynchronizationContext)", System.Threading.SynchronizationContext.Current));
            var coroutines = CoroutineWatch.Alive();
            foreach (var (routine, where) in coroutines) roots.Add(($"(coroutine {where})", routine));
            Plugin.Log($"[Test] roots: {roots.Count} roots, " + (CoroutineWatch.Watching ? $"{coroutines.Count} coroutines alive of {CoroutineWatch.Count} seen, " : "coroutines not watched (BB_WATCH_COROUTINES), ") +
                $"synchronization context {System.Threading.SynchronizationContext.Current?.GetType().Name ?? "none"}");
            return roots;
        }

        // Unity's types with a static constructor whose statics roots reads: ones every game has set up long before (their
        // events and caches), where reading them runs nothing new
        private static readonly HashSet<string> UnityStatics = new HashSet<string>
        {
            "UnityEngine.Application", "UnityEngine.SceneManagement.SceneManager", "UnityEngine.Camera", "UnityEngine.Canvas",
            "UnityEngine.Rendering.RenderPipelineManager", "UnityEngine.Display", "UnityEngine.Font", "UnityEngine.Cursor",
            "UnityEngine.UIElements.UIElementsRuntimeUtility", "UnityEngine.UIElements.UIElementsUtility",
            "UnityEngine.UIElements.PointerDeviceState", "UnityEngine.UIElements.EventDispatcher", "UnityEngine.UIElements.PanelSettings",
            "UnityEngine.UIElements.RuntimePanel", "UnityEngine.UIElements.BaseRuntimePanel", "UnityEngine.UIElements.Panel",
            "UnityEngine.UIElements.UIDocument", "UnityEngine.UIElements.VisualElement", "UnityEngine.UIElements.FocusController",
            "UnityEngine.UIElements.PointerCaptureHelper", "UnityEngine.UIElements.MouseCaptureController",
            "UnityEngine.InputSystem.InputSystem", "UnityEngine.EventSystems.EventSystem",
        };

        /**
         * Every coroutine a behaviour starts, held weakly with what it is and where it runs: Unity holds a running one
         * from native code, which no walk of fields finds, so roots adds those still alive. Only with
         * BB_WATCH_COROUTINES=1: a patch on every coroutine's start is more of the harness in what a copy runs, and how
         * often a game is kept moves with that.
         */
        [HarmonyLib.HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), new[] { typeof(System.Collections.IEnumerator) })]
        internal static class CoroutineWatch
        {
            private static readonly List<(WeakReference Routine, string Where)> Started = new List<(WeakReference, string)>();
            // How many it has seen since the copy began
            internal static int Count;

            internal static readonly bool Watching = Environment.GetEnvironmentVariable("BB_WATCH_COROUTINES") == "1";

            static bool Prepare() => Watching;

            static void Postfix(MonoBehaviour __instance, System.Collections.IEnumerator routine)
            {
                if (routine == null) return;
                string where;
                try { where = $"{routine.GetType().FullName} on {(__instance ? __instance.gameObject.name : "?")}"; } catch { where = routine.GetType().FullName; }
                lock (Started)
                {
                    if (Started.Count >= 4096) Started.RemoveAll(s => !s.Routine.IsAlive);
                    Started.Add((new WeakReference(routine), where));
                    Count++;
                }
            }

            internal static List<(object, string)> Alive()
            {
                lock (Started) return Started.Select(s => (s.Routine.Target, s.Where)).Where(s => s.Target != null).ToList();
            }
        }

        // roots' walk: breadth first, so the chain it finds is a shortest one
        private class HeapWalk
        {
            private readonly WeakReference _target;
            private List<(string Name, object Value)> _roots;
            private List<object> _skip;

            // The command it answers for, in its lines (roots, stackscan)
            private readonly string _label;
            // The root the chain it found starts at, once it has found one
            public string FoundRoot;

            public HeapWalk(WeakReference target, List<(string, object)> roots, IEnumerable<object> skip, string label = "roots")
            {
                _target = target;
                _roots = roots;
                _skip = skip.ToList();
                _label = label;
            }

            private class Node
            {
                public object Value;
                public Node Parent;
                public string Name;
            }

            internal class ByReference : IEqualityComparer<object>
            {
                public new bool Equals(object a, object b) => ReferenceEquals(a, b);
                public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
            }

            private readonly Dictionary<Type, System.Reflection.FieldInfo[]> _fields = new Dictionary<Type, System.Reflection.FieldInfo[]>();

            public void Run()
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                string path;
                try { path = Walk(); }
                catch (Exception e) { path = $"the walk failed: {e.Message}"; }
                _roots = null;
                _skip = null;
                _fields.Clear();
                Plugin.Log($"[Test] {_label} ({clock.Elapsed.TotalSeconds:F0} s): {path ?? "no chain from a static field or a live behaviour"}");
            }

            private string Walk()
            {
                object goal = _target.Target;
                if (goal == null) return "it was collected after all";
                var seen = new HashSet<object>(new ByReference());
                foreach (var skip in _skip) seen.Add(skip);
                var queue = new Queue<Node>();
                foreach (var (name, value) in _roots) Enqueue(queue, seen, value, null, name);
                long visited = 0;
                // Weak tables' values whose keys the walk hasn't reached yet, by key
                var keyed = new Dictionary<object, List<(object Value, Node Table, string Name)>>(new ByReference());
                while (queue.Count > 0)
                {
                    var node = queue.Dequeue();
                    if (ReferenceEquals(node.Value, goal))
                    {
                        var root = node;
                        while (root.Parent != null) root = root.Parent;
                        FoundRoot = root.Name;
                        return Describe(node, visited);
                    }
                    if (keyed.TryGetValue(node.Value, out var held))
                    {
                        keyed.Remove(node.Value);
                        foreach (var (v, table, name) in held) Enqueue(queue, seen, v, table, name);
                    }
                    if (++visited % 5000000 == 0) Plugin.Log($"[Test] {_label}: walked {visited} objects, {queue.Count} queued");
                    object value = node.Value;
                    var type = value.GetType();
                    // A ConditionalWeakTable's value is alive only while its key is reached some other way, as the collector
                    // has it (an ephemeron): followed once the walk reaches its key, not before. Following the values of
                    // every key alive showed cycles, a value leading back to its own key (EventOrderFix's, WalkerSpeedDelegates')
                    if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>))
                    {
                        if (type.GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(value) is Array entries)
                        {
                            var element = entries.GetType().GetElementType();
                            var keyField = element.GetField("key", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                            var valueField = element.GetField("value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                            foreach (var entry in entries)
                            {
                                object key = keyField?.GetValue(entry);
                                if (key == null || key.GetType() == typeof(object)) continue;
                                string name = $"[value for a {key.GetType().Name} key]";
                                if (seen.Contains(key)) Enqueue(queue, seen, valueField?.GetValue(entry), node, name);
                                else
                                {
                                    if (!keyed.TryGetValue(key, out var waiting)) keyed[key] = waiting = new List<(object, Node, string)>();
                                    waiting.Add((valueField?.GetValue(entry), node, name));
                                }
                            }
                        }
                        continue;
                    }
                    if (value is Array array)
                    {
                        var element = type.GetElementType();
                        if (element.IsPrimitive || element.IsEnum || element.IsPointer) continue;
                        int i = 0;
                        foreach (var item in array) Enqueue(queue, seen, item, node, $"[{i++}]");
                        continue;
                    }
                    if (value is Delegate d)
                    {
                        Enqueue(queue, seen, d.Target, node, $"(delegate {d.Method?.DeclaringType?.Name ?? "?"}.{d.Method?.Name ?? "(a dynamic method)"})");
                        foreach (var inner in d.GetInvocationList()) if (inner != d) Enqueue(queue, seen, inner, node, "(invocation)");
                        continue;
                    }
                    foreach (var field in Fields(type))
                    {
                        object child;
                        try { child = field.GetValue(value); } catch { continue; }
                        Enqueue(queue, seen, child, node, $".{field.Name}");
                    }
                }
                return null;
            }

            private System.Reflection.FieldInfo[] Fields(Type type)
            {
                if (_fields.TryGetValue(type, out var fields)) return fields;
                var all = new List<System.Reflection.FieldInfo>();
                for (var t = type; t != null; t = t.BaseType)
                    all.AddRange(t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
                        .Where(f => HoldsReferences(f.FieldType)));
                return _fields[type] = all.ToArray();
            }

            private static void Enqueue(Queue<Node> queue, HashSet<object> seen, object value, Node parent, string name)
            {
                if (value == null || value is string || value is System.Reflection.Pointer) return;
                var type = value.GetType();
                if (type.IsPrimitive || type.IsEnum || type.IsPointer) return;
                if (!seen.Add(value)) return;
                queue.Enqueue(new Node { Value = value, Parent = parent, Name = name });
            }

            private static string Describe(Node node, long visited)
            {
                var parts = new List<string>();
                for (var n = node; n != null; n = n.Parent) parts.Add($"{n.Name} ({n.Value.GetType().Name})");
                parts.Reverse();
                return $"after {visited} objects: " + string.Join(" -> ", parts);
            }
        }

        private class LoopSubscriber
        {
            public readonly List<Action<object>> Handlers = new List<Action<object>>();
            public void Handle(object _) { }
        }

        private class LoopMarker
        {
            public object Subscriber;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Action<object>, LoopMarker> ProbeLoopTable = new();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static List<WeakReference> CwtLoopProbe(int n)
        {
            var subscribers = new List<WeakReference>();
            for (int i = 0; i < n; i++)
            {
                var subscriber = new LoopSubscriber();
                Action<object> handler = subscriber.Handle;
                subscriber.Handlers.Add(handler);
                ProbeLoopTable.Add(handler, new LoopMarker { Subscriber = subscriber });
                subscribers.Add(new WeakReference(subscriber));
            }
            return subscribers;
        }

        // Each game's event bus as "scenes" first saw it
        private static readonly List<WeakReference> SceneBuses = new List<WeakReference>();

        // An object found on a stack, by type, and a delegate by its target's: a delegate made from a dynamic method (as
        // BeaverBuddies' performance code makes) throws on Method in this runtime
        private static string Describe(object value) => value is Delegate d ? $"{value.GetType().Name} of a {d.Target?.GetType().Name ?? "static"}" : value.GetType().Name;

        // stackfree: the words zeroed in a method of their own, the stack below scrubbed, then the collections and the check
        private string FreeFromStacks()
        {
            string zeroed = ZeroFirstGameWords();
            ScrubBelow(64);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var current = CurrentBus();
            int earlier = SceneBuses.Count(w => !ReferenceEquals(w.Target, current));
            var alive = SceneBuses.Select((w, i) => (w, i)).Where(p => p.w.IsAlive && !ReferenceEquals(p.w.Target, current)).Select(p => p.i + 1).ToList();
            return $"{zeroed}; then {alive.Count} of {earlier} earlier games alive [alive: {string.Join(" ", alive)}]";
        }

        // BB_WORD_DETAIL=1: each word stackfreeall finds, raw, with the words beside it and the frames it lies between
        private static readonly bool WordDetail = Environment.GetEnvironmentVariable("BB_WORD_DETAIL") == "1";

        // stackfreeall's set of the first game's own objects, once worked out, and whether it only counts
        private static volatile HashSet<object> _allOwn;
        private static bool _allDry;

        // stackfreeall at an update's start: the words zeroed in a method of their own, the set let go, the stack below
        // scrubbed, then the collections and the check
        private string FreeAllFromStacks()
        {
            string zeroed = ZeroOwnWords();
            // Emptied, not only let go: the set holds every one of the first game's objects, and a word left anywhere that
            // points at its arrays would keep them all
            _allOwn.Clear();
            _allOwn.TrimExcess();
            _allOwn = null;
            ScrubBelow(64);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            StackScan.SetOwn(null);
            return $"{zeroed}; then {AliveLine()}";
        }

        private string AliveLine()
        {
            var current = CurrentBus();
            int earlier = SceneBuses.Count(w => !ReferenceEquals(w.Target, current));
            var alive = SceneBuses.Select((w, i) => (w, i)).Where(p => p.w.IsAlive && !ReferenceEquals(p.w.Target, current)).Select(p => p.i + 1).ToList();
            return $"{alive.Count} of {earlier} earlier games alive [alive: {string.Join(" ", alive)}]";
        }

        /**
         * What reaches the first game's event bus, by kind of root, for what holds it beyond what the roots' walk starts
         * from: every class's static data (closed generic types' too), every thread's thread-statics, the strong GC handles,
         * the rest of the collector's uncollectable memory, and every thread's stack and registers (this thread's aside),
         * those pointing at objects of the game's own and those pointing elsewhere apart. Each kind searched on its own,
         * through no object the walk reached (none of which leads to the bus, or the bus would be among them), with the
         * first path found. Off the main thread, once stackfreeall has worked out the game's own objects.
         */
        private static string RootPaths(object bus, HashSet<object> reached)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var words = StackScan.RuntimeRootWords(out string summary);
            Plugin.Log($"[Test] rootpaths: {summary}; read in {clock.Elapsed.TotalSeconds:F1} s");
            var kinds = new Dictionary<string, List<(string, object)>>();
            var counts = new Dictionary<string, int>();
            var handleTypes = new Dictionary<string, int>();
            int dead = 0;
            void Add(string kind, Func<string> name, object value)
            {
                counts[kind] = counts.TryGetValue(kind, out int n) ? n + 1 : 1;
                if (value == null || value is string || value is Type || reached.Contains(value)) return;
                // Only from objects alive at the last collection: a dead one's fields can point anywhere
                if (!StackScan.Marked(value)) { dead++; return; }
                if (!kinds.TryGetValue(kind, out var list)) kinds[kind] = list = new List<(string, object)>();
                list.Add((name(), value));
            }
            foreach (var w in words)
            {
                object value = StackScan.ObjectAt(w.Word);
                if (w.Category == "handle" && value != null)
                {
                    string type = value.GetType().Name;
                    handleTypes[type] = handleTypes.TryGetValue(type, out int n) ? n + 1 : 1;
                }
                Add(w.Category, () => w.Where, value);
            }
            words = null;
            foreach (var (name, from, top, thread) in StackScan.OtherThreads())
            {
                foreach (var (address, value) in StackScan.PointeesIn(from, top))
                    Add(StackScan.IsOwn(value) ? "stack word into the game" : "stack word elsewhere", () => $"{name} #{thread}'s stack, {top - address} below its base, the word {Into(address, value)}{SlotWatch.History(thread, top - address)}", value);
                foreach (var (register, word, value) in StackScan.RegisterPointees(thread))
                    Add(StackScan.IsOwn(value) ? "stack word into the game" : "stack word elsewhere", () => $"{name}'s register {register}", value);
            }
            var said = new List<string>();
            // Static data outside the collector's heap isn't searched: it registers no static roots (0 KB) and scans no
            // library's data (GC_no_dls), so none of it is a root
            if (kinds.TryGetValue("stack word into the game", out var own))
            {
                var each = new List<string>();
                foreach (var root in own)
                {
                    string found = PathTo(bus, new List<(string, object)> { root }, reached, 4_000_000, out int searched, 0, out _);
                    each.Add(found != null ? $"REACHES IT, {found}" : $"doesn't ({searched} objects searched): {root.Item1}: {Describe(root.Item2)}");
                }
                said.Add("each stack word into the game: " + string.Join(" || ", each));
            }
            foreach (string kind in new[] { "static", "thread-static", "handle", "uncollectable", "stack word elsewhere", "stack word into the game" })
            {
                var roots = kinds.TryGetValue(kind, out var list) ? list : new List<(string, object)>();
                int explored = 0;
                string biggest = null;
                // The statics one root at a time, for which leads into what the walk didn't reach
                string path = roots.Count == 0 ? null : kind.StartsWith("static")
                    ? PathTo(bus, roots, reached, 15_000_000, out explored, 40_000_000, out biggest)
                    : PathTo(bus, roots, reached, 12_000_000, out explored, 0, out _);
                said.Add($"{kind}: {(counts.TryGetValue(kind, out int all) ? all : 0)} words, {roots.Count} at objects the walk didn't reach; " +
                    (roots.Count == 0 ? "nothing to search" : path != null ? $"REACHES IT: {path}" : $"none reaches it ({explored} objects searched)") +
                    (biggest != null ? $"; the most from one: {biggest}" : ""));
                roots.Clear();
                roots.TrimExcess();
            }
            kinds.Clear();
            said.Add($"{dead} words at objects the last collection didn't mark, not searched from");
            said.Add("the handles' targets: " + string.Join(", ", handleTypes.OrderByDescending(h => h.Value).Take(10).Select(h => $"{h.Key} {h.Value}")));
            return string.Join(" | ", said) + $" ({clock.Elapsed.TotalSeconds:F0} s)";
        }

        // Where a stack word points in its object: at its start, as a reference does, or so many bytes in (an unaligned
        // number is no reference)
        private static string Into(long address, object value)
        {
            if (!StackScan.ReadWord(address, out long word)) return "unread";
            long offset = word - StackScan.AddressOf(value);
            return offset == 0 ? "at its start" : $"+{offset} into it{(offset % 8 != 0 ? ", unaligned" : "")}";
        }

        // The first path from any of these roots to the target, by fields, array elements, delegates' targets and a
        // weak table's values whose keys are reached, through no object in avoid: the root's name and the types on the way
        // With total set, one root at a time (so many objects from each, so many in all, what one search saw skipped by the
        // next), and the roots that led to the most objects named. Everything it builds emptied before it returns: a stale
        // word left pointing at one of its tables would otherwise keep all it holds, the game among it
        private static string PathTo(object target, List<(string Name, object Value)> roots, HashSet<object> avoid, int most, out int explored, int total, out string biggest)
        {
            var parent = new Dictionary<object, object>(new HeapWalk.ByReference());
            var rootOf = new Dictionary<object, string>(new HeapWalk.ByReference());
            var queue = new Queue<object>();
            biggest = null;
            try
            {
                if (total <= 0) return PathFrom(target, roots, avoid, most, out explored, parent, rootOf, queue);
                explored = 0;
                var sizes = new List<(string, int)>();
                foreach (var root in roots)
                {
                    if (explored >= total) break;
                    if (rootOf.ContainsKey(root.Value) || parent.ContainsKey(root.Value)) continue;
                    string path = PathFrom(target, new List<(string, object)> { root }, avoid, Math.Min(most, total - explored), out int one, parent, rootOf, queue);
                    explored += one;
                    queue.Clear();
                    if (one > 1000) sizes.Add((root.Name, one));
                    if (path != null) return path;
                }
                biggest = string.Join(", ", sizes.OrderByDescending(s => s.Item2).Take(6).Select(s => $"{s.Item1} {s.Item2}"));
                return null;
            }
            finally
            {
                parent.Clear(); parent.TrimExcess();
                rootOf.Clear(); rootOf.TrimExcess();
                queue.Clear(); queue.TrimExcess();
            }
        }

        private static string PathFrom(object target, List<(string Name, object Value)> roots, HashSet<object> avoid, int most, out int explored,
            Dictionary<object, object> parent, Dictionary<object, string> rootOf, Queue<object> queue)
        {
            var fields = new Dictionary<Type, System.Reflection.FieldInfo[]>();
            explored = 0;
            foreach (var (name, value) in roots)
            {
                if (rootOf.ContainsKey(value)) continue;
                rootOf[value] = name;
                queue.Enqueue(value);
            }
            void Child(object child, object from)
            {
                try
                {
                    if (child == null || child is string || child is Type || child is System.Reflection.MemberInfo || child is System.Reflection.Pointer) return;
                    var type = child.GetType();
                    if (type == null || type.IsPrimitive || type.IsEnum || avoid.Contains(child) || rootOf.ContainsKey(child) || parent.ContainsKey(child)) return;
                    parent[child] = from;
                    queue.Enqueue(child);
                }
                catch (Exception) { }
            }
            while (queue.Count > 0 && explored < most)
            {
                object item = queue.Dequeue();
                explored++;
                if (ReferenceEquals(item, target))
                {
                    var chain = new List<string>();
                    object at = item;
                    while (parent.TryGetValue(at, out var up)) { chain.Add(Describe(at)); at = up; }
                    chain.Add(Describe(at));
                    chain.Reverse();
                    if (chain.Count > 24) chain = chain.Take(12).Append($"... {chain.Count - 22} more ...").Concat(chain.Skip(chain.Count - 10)).ToList();
                    return $"{rootOf[at]}: {string.Join(" > ", chain)}";
                }
                var type = item.GetType();
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>))
                {
                    if (type.GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(item) is Array entries)
                    {
                        var element = entries.GetType().GetElementType();
                        var keyField = element.GetField("key", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        var valueField = element.GetField("value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        foreach (var entry in entries)
                        {
                            object key = keyField?.GetValue(entry), v = valueField?.GetValue(entry);
                            if (key != null && (avoid.Contains(key) || parent.ContainsKey(key) || rootOf.ContainsKey(key))) Child(v, item);
                        }
                    }
                    continue;
                }
                if (item is Array array)
                {
                    if (!HoldsReferences(type.GetElementType())) continue;
                    foreach (var e in array) Child(e, item);
                    continue;
                }
                if (item is Delegate d)
                {
                    foreach (var inner in d.GetInvocationList()) { Child(inner.Target, item); if (inner != d) Child(inner, item); }
                    Child(InvocationArray(d), item);
                    continue;
                }
                if (!fields.TryGetValue(type, out var list))
                {
                    var all = new List<System.Reflection.FieldInfo>();
                    for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                        all.AddRange(t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
                            .Where(f => HoldsReferences(f.FieldType)));
                    fields[type] = list = all.ToArray();
                }
                foreach (var field in list)
                {
                    object child;
                    try { child = field.GetValue(item); } catch { continue; }
                    Child(child, item);
                }
            }
            return null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private unsafe string ZeroOwnWords()
        {
            var own = _allOwn;
            var hits = new List<string>();
            int words = 0;
            foreach (var (address, value) in StackScan.MainThreadPointees(_updateFrame))
            {
                if (!own.Contains(value)) continue;
                words++;
                if (!_allDry) *(long*)address = 0;
                if (hits.Count < 12) hits.Add($"main {StackScan.BelowBase(address)} below its base: {Describe(value)}");
            }
            foreach (var (name, from, top, thread) in StackScan.OtherThreads())
            {
                foreach (var (address, value) in StackScan.PointeesIn(from, top))
                {
                    if (!own.Contains(value)) continue;
                    words++;
                    if (!_allDry) *(long*)address = 0;
                    if (hits.Count < 12) hits.Add($"{name} #{thread} {top - address} below its base: {Describe(value)}{SlotWatch.History(thread, top - address)}{(WordDetail ? StackScan.WordDetail(thread, address, top) : "")}");
                }
                foreach (var (register, word, value) in StackScan.RegisterPointees(thread))
                {
                    if (!own.Contains(value)) continue;
                    words++;
                    bool zeroed = !_allDry && StackScan.ZeroRegister(thread, register, word);
                    if (hits.Count < 12) hits.Add($"{name} register {register}{(_allDry || zeroed ? "" : " (changed)")}: {Describe(value)}");
                }
            }
            string tls = ClearPoolThreadStatics(own);
            return (words == 0 ? "no word on any stack or register points into the first game"
                : $"{words} words pointing into the first game {(_allDry ? "found (dry)" : "zeroed")}: {string.Join("; ", hits)}") + $"; {tls}";
        }

        // The [ThreadStatic] fields of every assembly's non-generic types, but Unity's types with a static constructor
        // (reading one off the main thread can run it there)
        private static List<System.Reflection.FieldInfo> _threadStatics;
        private static List<System.Reflection.FieldInfo> ThreadStatics()
        {
            if (_threadStatics != null) return _threadStatics;
            var found = new List<System.Reflection.FieldInfo>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                bool unity = assembly.GetName().Name.StartsWith("Unity");
                Type[] types;
                try { types = assembly.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var type in types)
                {
                    if (type.ContainsGenericParameters || (unity && type.TypeInitializer != null)) continue;
                    System.Reflection.FieldInfo[] fields;
                    try { fields = type.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic); } catch { continue; }
                    found.AddRange(fields.Where(f => !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && f.IsDefined(typeof(ThreadStaticAttribute), false)));
                }
            }
            return _threadStatics = found;
        }

        // On the thread pool's threads, each one's [ThreadStatic] values that lead into the first game (the value, or an
        // object within a few fields of it, among its own objects) cleared on that thread (stackfreeall dry: counted)
        private static string ClearPoolThreadStatics(HashSet<object> own)
        {
            var fields = ThreadStatics();
            System.Threading.ThreadPool.GetMinThreads(out int min, out _);
            int items = Math.Max(64, min * 4);
            var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
            var found = new System.Collections.Concurrent.ConcurrentBag<string>();
            using var done = new System.Threading.CountdownEvent(items);
            for (int i = 0; i < items; i++)
            {
                System.Threading.ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        if (!threads.TryAdd(System.Threading.Thread.CurrentThread.ManagedThreadId, true)) return;
                        foreach (var field in fields)
                        {
                            object value;
                            try { value = field.GetValue(null); } catch { continue; }
                            if (value == null || !LeadsInto(value, own, 3, 5000)) continue;
                            found.Add($"pool thread {System.Threading.Thread.CurrentThread.ManagedThreadId}: {field.DeclaringType?.Name}.{field.Name}");
                            if (!_allDry) { try { field.SetValue(null, null); } catch { } }
                        }
                    }
                    finally
                    {
                        System.Threading.Thread.Sleep(20);
                        done.Signal();
                    }
                });
            }
            done.Wait(30000);
            return $"{fields.Count} thread-static fields read on {threads.Count} pool threads, {found.Count} leading into the first game{(_allDry ? "" : " cleared")}" +
                (found.Count > 0 ? ": " + string.Join("; ", found.Take(8)) : "");
        }

        // Whether an object, or one within so many fields of it (no more than so many looked at), is among these
        private static bool LeadsInto(object start, HashSet<object> own, int depth, int most)
        {
            var seen = new HashSet<object>(new HeapWalk.ByReference());
            var level = new List<object> { start };
            for (int d = 0; d <= depth && level.Count > 0 && seen.Count < most; d++)
            {
                var next = new List<object>();
                foreach (var item in level)
                {
                    if (item == null || !seen.Add(item)) continue;
                    if (own.Contains(item)) return true;
                    var type = item.GetType();
                    if (type.IsPrimitive || item is string) continue;
                    if (item is Array array) { if (!type.GetElementType().IsPrimitive) { int i = 0; foreach (var e in array) { if (e != null && i++ < 256) next.Add(e); } } continue; }
                    for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                        foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                        {
                            if (f.FieldType.IsPrimitive || f.FieldType.IsEnum || f.FieldType.IsPointer) continue;
                            object child;
                            try { child = f.GetValue(item); } catch { continue; }
                            if (child != null && !(child is ValueType)) next.Add(child);
                        }
                }
                level = next;
            }
            return false;
        }

        // A multicast delegate's own invocation list (Mono's MulticastDelegate.delegates), or null
        private static readonly System.Reflection.FieldInfo DelegatesField = typeof(MulticastDelegate).GetField("delegates", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private static object InvocationArray(Delegate d) => d is MulticastDelegate && DelegatesField != null ? DelegatesField.GetValue(d) : null;

        // Whether a value of this type can hold a reference: a class, or a struct with a field that can. A struct with none
        // (a Vector3, a water column's numbers) is skipped by the walks, which would otherwise box every one they read
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> Referencing = new System.Collections.Concurrent.ConcurrentDictionary<Type, bool>();
        private static bool HoldsReferences(Type type)
        {
            if (type.IsPrimitive || type.IsEnum || type.IsPointer) return false;
            if (!type.IsValueType) return true;
            if (Referencing.TryGetValue(type, out bool known)) return known;
            Referencing[type] = false;
            bool holds = type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Any(f => f.FieldType != type && HoldsReferences(f.FieldType));
            Referencing[type] = holds;
            return holds;
        }

        // Every object reached from these by fields, array elements and delegates' targets, not entering any already in
        // avoid; of a ConditionalWeakTable, a value once its key is reached, as the collector does
        private static HashSet<object> Reach(List<object> starts, HashSet<object> avoid)
        {
            var seen = new HashSet<object>(new HeapWalk.ByReference());
            var keyed = new Dictionary<object, List<object>>(new HeapWalk.ByReference());
            var queue = new Queue<object>();
            void Add(object o)
            {
                if (o == null || o is string || o is Type || o is System.Reflection.MemberInfo || o is System.Reflection.Pointer) return;
                var type = o.GetType();
                if (type.IsPrimitive || type.IsEnum) return;
                if (avoid != null && avoid.Contains(o)) return;
                if (seen.Add(o)) queue.Enqueue(o);
            }
            var fields = new Dictionary<Type, System.Reflection.FieldInfo[]>();
            foreach (var o in starts) Add(o);
            while (queue.Count > 0)
            {
                object value = queue.Dequeue();
                if (keyed.TryGetValue(value, out var held)) { keyed.Remove(value); foreach (var v in held) Add(v); }
                var type = value.GetType();
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>))
                {
                    if (type.GetField("data", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(value) is Array entries)
                    {
                        var element = entries.GetType().GetElementType();
                        var keyField = element.GetField("key", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        var valueField = element.GetField("value", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                        foreach (var entry in entries)
                        {
                            object key = keyField?.GetValue(entry), v = valueField?.GetValue(entry);
                            if (key == null || v == null) continue;
                            if (seen.Contains(key) || (avoid != null && avoid.Contains(key))) Add(v);
                            else { if (!keyed.TryGetValue(key, out var list)) keyed[key] = list = new List<object>(); list.Add(v); }
                        }
                    }
                    continue;
                }
                if (value is Array array)
                {
                    if (!HoldsReferences(type.GetElementType())) continue;
                    foreach (var item in array) Add(item);
                    continue;
                }
                if (value is Delegate d)
                {
                    foreach (var inner in d.GetInvocationList()) { Add(inner.Target); if (inner != d) Add(inner); }
                    // The invocation list itself: GetInvocationList gives a copy, and a word left pointing at the real one
                    // keeps every delegate in it
                    Add(InvocationArray(d));
                    continue;
                }
                if (!fields.TryGetValue(type, out var list2))
                {
                    var all = new List<System.Reflection.FieldInfo>();
                    for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                        all.AddRange(t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
                            .Where(f => HoldsReferences(f.FieldType)));
                    fields[type] = list2 = all.ToArray();
                }
                foreach (var field in list2)
                {
                    object child;
                    try { child = field.GetValue(value); } catch { continue; }
                    Add(child);
                }
            }
            // Emptied, so a stale word left pointing at its tables keeps nothing
            foreach (var held in keyed.Values) held.Clear();
            keyed.Clear();
            keyed.TrimExcess();
            queue.TrimExcess();
            return seen;
        }

        // hostsavewait's save, loaded once a guest has connected, and when one did
        private static Timberborn.GameSaveRepositorySystem.SaveReference _loadWhenJoined;
        private static float _joinedAt = -1;
        private static bool _hooked, _guestWaiting;

        private void LoadWhenJoined()
        {
            if (_loadWhenJoined == null) return;
            if (!(BeaverBuddies.IO.EventIO.Get() is BeaverBuddies.IO.ServerEventIO server) || server.NetBase == null) return;
            if (_joinedAt < 0)
            {
                // A guest counts as in only once it has the map, which needs the load: its connection is the server's
                // "Waiting for map..." as it waits for one to send
                if (!_hooked) { server.NetBase.OnLog += m => { if (m != null && m.Contains("Waiting for map")) _guestWaiting = true; }; _hooked = true; }
                if (!_guestWaiting) return;
                _joinedAt = Time.realtimeSinceStartup;
                Plugin.Log("[Test] hostsavewait: a guest connected; loading in 3 s");
                return;
            }
            if (Time.realtimeSinceStartup - _joinedAt < 3) return;
            var save = _loadWhenJoined;
            _loadWhenJoined = null;
            Plugin.Log("[Test] hostsavewait: loading");
            _gameSceneLoader.StartSaveGame(save);
        }

        /**
         * BB_DISMANTLE (1, or 2 to empty big arrays and collections too): a game taken apart once it's replaced, so a stray
         * number that keeps one of its objects keeps little more. As a load from a game starts, the game's singletons and
         * every entity's components (and its component cache) are listed; in the next game's first update each of them has
         * every reference field set to null, but any that the new game has too. Whether what a host keeps of an earlier
         * game shrinks to almost nothing, as the mod could do it.
         */
        private static readonly int Dismantle = int.TryParse(Environment.GetEnvironmentVariable("BB_DISMANTLE"), out int dm) ? dm : 0;
        private static List<object> _dismantle;
        private static object _dismantleBus;

        internal void CaptureForDismantle()
        {
            if (Dismantle == 0) return;
            var bus = CurrentBus();
            if (bus == null || ReferenceEquals(bus, _dismantleBus)) return;
            const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var list = new List<object>(Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>());
            int singletons = list.Count, components = 0, entities = 0;
            var registryType = HarmonyLib.AccessTools.TypeByName("Timberborn.EntitySystem.EntityRegistry");
            object registry = typeof(Bindito.Core.IContainer).GetMethods().First(m => m.Name == "GetInstance" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                .MakeGenericMethod(registryType).Invoke(_container, null);
            var cacheField = HarmonyLib.AccessTools.Field(HarmonyLib.AccessTools.TypeByName("Timberborn.BaseComponentSystem.BaseComponent"), "_componentCache");
            if (registry?.GetType().GetField("_entitiesInInstantiationOrder", Any)?.GetValue(registry) is System.Collections.IList found)
                foreach (object entity in found)
                {
                    object cache = entity == null ? null : cacheField?.GetValue(entity);
                    if (cache == null) continue;
                    entities++;
                    list.Add(cache);
                    if (cache.GetType().GetField("_components", Any)?.GetValue(cache) is System.Collections.IList parts)
                        foreach (object part in parts) { if (part != null) { list.Add(part); components++; } }
                }
            _dismantle = list;
            _dismantleBus = bus;
            Plugin.Log($"[Test] dismantle: listed {singletons} singletons and {components} components of {entities} entities in {clock.ElapsedMilliseconds} ms");
        }

        private void DismantleStep()
        {
            if (_dismantle == null) return;
            var bus = CurrentBus();
            if (bus == null || ReferenceEquals(bus, _dismantleBus)) return;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var current = new HashSet<object>(Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>(), new HeapWalk.ByReference());
            if (Dismantle >= 3)
            {
                // 3: off the main thread, each type's fields looked up once, and objects with a finalizer left whole (a
                // finalizer may use its fields)
                var taken = _dismantle;
                _dismantle = null;
                _dismantleBus = null;
                new System.Threading.Thread(() =>
                {
                    try
                    {
                        var known = new Dictionary<Type, System.Reflection.FieldInfo[]>();
                        int done = 0, set = 0, cleared = 0, kept = 0, finalizable = 0;
                        foreach (object o in taken)
                        {
                            if (current.Contains(o)) { kept++; continue; }
                            var type = o.GetType();
                            if (!known.TryGetValue(type, out var list))
                            {
                                var all = new List<System.Reflection.FieldInfo>();
                                bool finalizer = type.GetMethod("Finalize", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.DeclaringType != typeof(object);
                                if (!finalizer)
                                    for (var at = type; at != null && at != typeof(object) && at != typeof(UnityEngine.Object) && at != typeof(MonoBehaviour); at = at.BaseType)
                                        all.AddRange(at.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
                                            .Where(f => !f.FieldType.IsValueType && !f.FieldType.IsPointer));
                                known[type] = list = finalizer ? null : all.ToArray();
                            }
                            if (list == null) { finalizable++; continue; }
                            done++;
                            foreach (var field in list)
                            {
                                try
                                {
                                    object value = field.GetValue(o);
                                    if (value == null) continue;
                                    if (value is Array array && array.Length >= 1024 && HoldsReferences(array.GetType().GetElementType())) { Array.Clear(array, 0, array.Length); cleared++; }
                                    else if (value is System.Collections.ICollection held && held.Count >= 1024 && !(value is Array) && value.GetType().Namespace == "System.Collections.Generic")
                                    {
                                        value.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(value, null);
                                        cleared++;
                                    }
                                    field.SetValue(o, null);
                                    set++;
                                }
                                catch (Exception) { }
                            }
                        }
                        taken.Clear();
                        taken.TrimExcess();
                        Plugin.Log($"[Test] dismantle: off the main thread, {set} reference fields of {done} objects set to null, {cleared} big arrays and collections emptied, {kept} objects the new game has too and {finalizable} with a finalizer left alone, in {clock.ElapsedMilliseconds} ms");
                    }
                    catch (Exception e) { Plugin.Log($"[Test] dismantle failed: {e.Message}"); }
                }) { IsBackground = true, Priority = System.Threading.ThreadPriority.BelowNormal, Name = "BB dismantle" }.Start();
                return;
            }
            int objects = 0, fields = 0, emptied = 0, shared = 0;
            foreach (object o in _dismantle)
            {
                if (current.Contains(o)) { shared++; continue; }
                objects++;
                fields += DismantleFields(o, ref emptied);
            }
            _dismantle.Clear();
            _dismantle.TrimExcess();
            _dismantle = null;
            _dismantleBus = null;
            Plugin.Log($"[Test] dismantle: {fields} reference fields of {objects} objects set to null, {emptied} big arrays and collections emptied, {shared} objects the new game has too left alone, in {clock.ElapsedMilliseconds} ms");
        }

        private static int DismantleFields(object target, ref int emptied)
        {
            int fields = 0;
            for (var type = target.GetType(); type != null && type != typeof(object) && type != typeof(UnityEngine.Object) && type != typeof(MonoBehaviour); type = type.BaseType)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.IsValueType || field.FieldType.IsPointer) continue;
                    try
                    {
                        if (Dismantle >= 2)
                        {
                            object value = field.GetValue(target);
                            if (value is Array array && array.Length >= 1024 && HoldsReferences(array.GetType().GetElementType())) { Array.Clear(array, 0, array.Length); emptied++; }
                            else if (value is System.Collections.ICollection held && held.Count >= 1024 && !(value is Array) && value.GetType().Namespace == "System.Collections.Generic")
                            {
                                value.GetType().GetMethod("Clear", Type.EmptyTypes)?.Invoke(value, null);
                                emptied++;
                            }
                        }
                        field.SetValue(target, null);
                        fields++;
                    }
                    catch (Exception) { }
                }
            return fields;
        }

        /**
         * BB_RESERVE_HOT=1: the heap address Unity's stack constant reads as (0x5afe5afe with a 1 above it, 5.83 GB, where
         * the first game loaded would lay its big arrays) taken by an array of bytes of the harness's own, kept for good,
         * before any game loads: arrays of 8 MB made at the main menu until one covers it, the rest let go. Whatever a
         * thread's stack keeps at that address is then this array, which holds nothing.
         */
        private static byte[] _reserved;
        private static bool _reserveTried;

        private static void ReserveHotAddress()
        {
            if (_reserveTried || Environment.GetEnvironmentVariable("BB_RESERVE_HOT") != "1") return;
            _reserveTried = true;
            const long Target = 0x15afe5afeL;
            const int Size = 8 << 20;
            var spare = new List<byte[]>();
            long first = 0, last = 0;
            for (int i = 0; i < 400 && _reserved == null; i++)
            {
                var block = new byte[Size];
                long at = StackScan.AddressOf(block);
                if (i == 0) first = at;
                last = at;
                if (at <= Target && Target < at + Size) _reserved = block;
                else spare.Add(block);
            }
            int made = spare.Count + (_reserved == null ? 0 : 1);
            spare.Clear();
            GC.Collect();
            Plugin.Log($"[Test] reserve: {(_reserved != null ? "covered" : "NOT covered")} 0x{Target:x} after {made} arrays of 8 MB, the first at 0x{first:x}, the last at 0x{last:x}");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static unsafe string LogProbe()
        {
            long marker = 0;
            long top = ((long)&marker) & ~7L;
            const int Bytes = 16384;
            string Read()
            {
                int constants = 0, upperOne = 0, heap = 0;
                var where = new List<string>();
                for (long at = top - Bytes; at < top - 64; at += 8)
                {
                    long word = *(long*)at;
                    if ((word & 0xffffffffL) == 0x5afe5afeL)
                    {
                        constants++;
                        if (word == 0x15afe5afeL) upperOne++;
                        if (where.Count < 6) where.Add($"0x{word:x} {top - at} below");
                    }
                    else if (StackScan.TypeInto(word) != null) heap++;
                }
                return $"{constants} words ending 0x5afe5afe ({upperOne} of them 0x15afe5afe{(where.Count > 0 ? ": " + string.Join(", ", where) : "")}), {heap} words into heap objects";
            }
            ScrubBelow(8);
            string before = Read();
            Plugin.Log("[Test] logprobe: a line, as a loop logs before it waits");
            string afterPlugin = Read();
            ScrubBelow(8);
            Debug.Log("[Test] logprobe: a line through Unity's own log");
            string afterUnity = Read();
            return $"zeroed: {before} | after Plugin.Log: {afterPlugin} | zeroed again, after Debug.Log: {afterUnity}";
        }

        private static bool _cleanPending;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private string CleanCheck()
        {
            ScrubBelow(64);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            string alive = AliveLine();
            string heap = StackScan.HeapByType(1);
            return $"{alive}; {heap.Substring(0, Math.Min(heap.Length, 90))}";
        }

        // stackfree asked for, to be done at the next update's start
        private static bool _freePending, _freeDry;
        private static bool _severPending, _severDry;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private string Sever()
        {
            int singletons = 0, fields = 0, components = 0;
            long before = GC.GetTotalMemory(true);
            // Every entity's components first (the game's entity registry lists them, and each one's component cache
            // holds its components), while the registry still has them
            foreach (var (reference, name) in CensusMarks)
            {
                if (name != "EntityRegistry" || !(reference.Target is object registry)) continue;
                components += SeverEntities(registry, ref fields);
            }
            foreach (var (reference, _) in CensusMarks) SeverOne(reference, ref singletons, ref fields);
            ScrubBelow(64);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long after = GC.GetTotalMemory(true);
            int alive = CensusMarks.Count(m => m.Ref.IsAlive);
            return $"{fields} reference fields of {singletons} singletons and {components} entities' components {(_severDry ? "counted (dry)" : "set to null")}; then {alive} of {CensusMarks.Count} singletons alive, " +
                $"{AliveLine()}, heap {before >> 20} MB before, {after >> 20} MB after";
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void SeverOne(WeakReference reference, ref int singletons, ref int fields)
        {
            object singleton = reference.Target;
            if (singleton == null) return;
            singletons++;
            fields += SeverFields(singleton);
        }

        // Each entity's components, and its component cache, let go of every reference; how many components
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int SeverEntities(object registry, ref int fields)
        {
            const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            if (!(registry.GetType().GetField("_entitiesInInstantiationOrder", Any)?.GetValue(registry) is System.Collections.IList entities)) return 0;
            var cacheField = HarmonyLib.AccessTools.Field(HarmonyLib.AccessTools.TypeByName("Timberborn.BaseComponentSystem.BaseComponent"), "_componentCache");
            int components = 0;
            foreach (object entity in entities.Cast<object>().ToList())
            {
                object cache = entity == null ? null : cacheField?.GetValue(entity);
                if (cache?.GetType().GetField("_components", Any)?.GetValue(cache) is System.Collections.IList list)
                    foreach (object component in list.Cast<object>().ToList()) { if (component == null) continue; components++; fields += SeverFields(component); }
                if (cache != null) fields += SeverFields(cache);
            }
            return components;
        }

        // An object's reference fields set to null (counted only, with sever dry); how many
        private static int SeverFields(object target)
        {
            int fields = 0;
            for (var type = target.GetType(); type != null && type != typeof(object) && type != typeof(UnityEngine.Object); type = type.BaseType)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    if (field.FieldType.IsValueType || field.FieldType.IsPointer) continue;
                    fields++;
                    if (_severDry) continue;
                    try
                    {
                        // BB_SEVER_CLEAR=1: what it holds emptied first, an array or a collection, so a stale word left
                        // pointing at one of those keeps nothing either
                        if (SeverClear) ClearHeld(field.GetValue(target));
                        field.SetValue(target, null);
                    }
                    catch (Exception) { }
                }
            return fields;
        }

        private static readonly bool SeverClear = Environment.GetEnvironmentVariable("BB_SEVER_CLEAR") == "1";

        private static void ClearHeld(object value)
        {
            switch (value)
            {
                case null: return;
                case Array array:
                    if (HoldsReferences(array.GetType().GetElementType())) Array.Clear(array, 0, array.Length);
                    return;
                case System.Collections.IDictionary dictionary when !dictionary.IsReadOnly && !dictionary.IsFixedSize:
                    dictionary.Clear();
                    return;
                case System.Collections.IList list when !list.IsReadOnly && !list.IsFixedSize:
                    list.Clear();
                    return;
            }
            var type = value.GetType();
            if (type.IsGenericType && type.Namespace == "System.Collections.Generic")
                type.GetMethod("Clear", Type.EmptyTypes)?.Invoke(value, null);
        }

        // stackfree's game: in a static field, not a local, so no frame the scan reads holds it
        private static EventBus _freeTarget;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private string ZeroFirstGameWords()
        {
            _freeTarget = SceneBuses.Count > 0 ? SceneBuses[0].Target as EventBus : null;
            if (_freeTarget == null) return "the first game is gone already";
            int depth = int.TryParse(Environment.GetEnvironmentVariable("BB_SCAN_DEPTH"), out int d0) ? d0 : 20;
            int most = int.TryParse(Environment.GetEnvironmentVariable("BB_SCAN_MOST"), out int m0) ? m0 : 500000;
            var hits = new List<string>();
            int failed = 0;
            failed += ZeroIn("main", StackScan.BelowBase(0), StackScan.MainThreadPointees(_updateFrame), hits, depth, most);
            foreach (var (name, from, top, thread) in StackScan.OtherThreads())
            {
                failed += ZeroIn(name, top, StackScan.PointeesIn(from, top), hits, depth, most);
                // And its registers, which the collector scans as it holds each thread still
                foreach (var (register, word, value) in StackScan.RegisterPointees(thread))
                {
                    if (!ReferenceEquals(BusWithin(value, depth, most), _freeTarget)) continue;
                    bool zeroed = !_freeDry && StackScan.ZeroRegister(thread, register, word);
                    hits.Add($"{name} register {(register < 29 ? "x" + register : register == 29 ? "fp" : "lr")}{(_freeDry || zeroed ? "" : " (changed, not zeroed)")}: {Describe(value)}");
                }
            }
            _freeTarget = null;
            return (hits.Count == 0 ? "no word on any stack leads to the first game" : $"{hits.Count} words leading to the first game {(_freeDry ? "found (dry)" : "zeroed")}: {string.Join("; ", hits.Take(10))}")
                + (failed > 0 ? $" ({failed} hits that couldn't be zeroed or named)" : "");
        }

        // The words of one stack whose objects lead to stackfree's game, zeroed; how many of them failed
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static unsafe int ZeroIn(string thread, long top, List<(long Address, object Value)> pointees, List<string> hits, int depth, int most)
        {
            int failed = 0;
            foreach (var (address, value) in pointees)
            {
                if (!ReferenceEquals(BusWithin(value, depth, most), _freeTarget)) continue;
                try
                {
                    if (!_freeDry) *(long*)address = 0;
                    hits.Add($"{thread} {top - address} below its base: {Describe(value)}");
                }
                catch (Exception) { failed++; }
            }
            return failed;
        }

        // rootscan: what the collector's static roots point at that leads to an earlier game, by library and symbol
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private unsafe string ScanStaticRoots(bool zero)
        {
            var current = CurrentBus();
            var roots = StackScan.StaticRoots(out string said);
            int objects = 0;
            var leads = new List<string>();
            foreach (var (from, to) in roots)
            {
                foreach (var (address, value) in StackScan.PointeesIn(from & ~7L, to))
                {
                    objects++;
                    var bus = BusWithin(value, 8, 20000);
                    if (bus == null || ReferenceEquals(bus, current) || !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) continue;
                    if (zero) *(long*)address = 0;
                    leads.Add($"{StackScan.Where(address)}: " + Describe(value));
                }
            }
            return $"{said}, {objects} objects pointed at, {leads.Count} leading to an earlier game{(zero ? " zeroed" : "")}" +
                (leads.Count > 0 ? ": " + string.Join("; ", leads.Take(12)) : "");
        }

        // threadscan: what every other thread's stack points at that leads to an earlier game, by thread
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private unsafe string ScanThreads(bool zero)
        {
            var current = CurrentBus();
            // How far each object found is searched (BB_SCAN_DEPTH fields, BB_SCAN_MOST objects): 8 and 20,000 by default
            int depth = int.TryParse(Environment.GetEnvironmentVariable("BB_SCAN_DEPTH"), out int d0) ? d0 : 8;
            int most = int.TryParse(Environment.GetEnvironmentVariable("BB_SCAN_MOST"), out int m0) ? m0 : 20000;
            var threads = StackScan.OtherThreads();
            var report = new List<string>();
            int leading = 0;
            foreach (var (name, from, top, _) in threads)
            {
                int objects = 0;
                var leads = new List<string>();
                foreach (var (address, value) in StackScan.PointeesIn(from, top))
                {
                    objects++;
                    var bus = BusWithin(value, depth, most);
                    if (bus == null || ReferenceEquals(bus, current) || !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) continue;
                    leading++;
                    if (zero) *(long*)address = 0;
                    leads.Add($"{top - address} below its base: " + Describe(value));
                }
                if (objects > 0) report.Add($"{name} ({top - from} bytes, {objects} objects" + (leads.Count > 0 ? $", LEADING TO AN EARLIER GAME: {string.Join(", ", leads.Take(6))}" : "") + ")");
            }
            return $"{threads.Count} other threads, {leading} words leading to an earlier game{(zero ? " zeroed" : "")}; " + string.Join("; ", report);
        }

        // stackzero's frames to go, whether it only counts, and what it has done
        private static int _zeroFrames, _zeroed, _zeroRun;
        private static bool _zeroDry;
        private static readonly List<string> ZeroLog = new List<string>();

        // A frame of stackzero: the words found and zeroed in a method of their own, then, in the last frame, the stack
        // below zeroed (where that method's frames held the delegates) and the check
        private void ZeroStep()
        {
            _zeroRun++;
            _zeroed += ZeroWords();
            if (--_zeroFrames > 0) return;
            ScrubBelow(64);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var current = CurrentBus();
            int earlier = SceneBuses.Count(w => !ReferenceEquals(w.Target, current));
            var alive = SceneBuses.Select((w, i) => (w, i)).Where(p => p.w.IsAlive && !ReferenceEquals(p.w.Target, current)).Select(p => p.i + 1).ToList();
            Plugin.Log($"[Test] stackzero: {_zeroRun} frames, {(_zeroDry ? "found" : "zeroed")} {_zeroed} words leading to an earlier game " +
                $"({string.Join("; ", ZeroLog)}); {alive.Count} of {earlier} earlier games alive [alive: {string.Join(" ", alive)}]");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private unsafe int ZeroWords()
        {
            var current = CurrentBus();
            int count = 0;
            foreach (var (address, value) in StackScan.MainThreadPointees())
            {
                var bus = BusWithin(value, 8, 20000);
                if (bus == null || ReferenceEquals(bus, current) || !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) continue;
                if (!_zeroDry) *(long*)address = 0;
                count++;
                string slot = $"{StackScan.BelowBase(address)} below the base: " + Describe(value);
                if (ZeroLog.Count < 10 && !ZeroLog.Contains(slot)) ZeroLog.Add(slot);
            }
            return count;
        }

        // The first event bus within so many fields of an object (of a delegate, its targets), looking at no more than so
        // many objects
        private static EventBus BusWithin(object value, int depth, int most)
        {
            var seen = new HashSet<object>(new HeapWalk.ByReference());
            var level = value is Delegate d0 ? d0.GetInvocationList().Select(d => d.Target).Where(t => t != null).ToList() : new List<object> { value };
            for (int d = 0; d <= depth && level.Count > 0 && seen.Count < most; d++)
            {
                var next = new List<object>();
                foreach (var item in level)
                {
                    if (item is EventBus bus) return bus;
                    if (!seen.Add(item)) continue;
                    var type = item.GetType();
                    if (type.IsPrimitive || item is string || item is Type || item is System.Reflection.MemberInfo) continue;
                    if (item is Array array)
                    {
                        if (type.GetElementType().IsPrimitive) continue;
                        int i = 0;
                        foreach (var element in array) { if (element != null && i++ < 64) next.Add(element); }
                        continue;
                    }
                    for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                    {
                        foreach (var field in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                        {
                            if (field.FieldType.IsPrimitive || field.FieldType.IsEnum || field.FieldType.IsPointer) continue;
                            object child;
                            try { child = field.GetValue(item); } catch { continue; }
                            if (child != null && !(child is ValueType)) next.Add(child);
                        }
                    }
                }
                level = next;
            }
            return null;
        }

        // About 16 KB times so many of the stack below this frame written with zeros
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int ScrubBelow(int depth)
        {
            Span<byte> block = stackalloc byte[16384];
            block.Clear();
            return depth <= 0 ? block[0] : ScrubBelow(depth - 1) + block[1];
        }

        // stackclear: up to five rounds of finding a word on the main thread's stack that leads to the earliest earlier
        // game and zeroing it. Words in frames still live, but ones that point into a game no longer played
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private unsafe string ClearStackHolds()
        {
            var cleared = new List<string>();
            for (int round = 0; round < 5; round++)
            {
                string root = FindStackHold();
                if (root == null) break;
                var match = Regex.Match(root, "at 0x([0-9a-f]+)");
                if (!match.Success) break;
                long address = long.Parse(match.Groups[1].Value, NumberStyles.HexNumber);
                *(long*)address = 0;
                cleared.Add(root);
            }
            return cleared.Count == 0 ? "no word on the stack leads to an earlier game" : $"{cleared.Count} words zeroed: " + string.Join("; ", cleared);
        }

        // The root a walk from the stack's objects alone finds the earliest earlier game from, or null. In a method of its
        // own, so what it holds is gone from the stack once it returns
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private string FindStackHold()
        {
            var stack = StackScan.MainThreadObjects(out _);
            var current = Get<EventBus>();
            var target = new WeakReference(SceneBuses.Select(w => w.Target).FirstOrDefault(t => t != null && !ReferenceEquals(t, current)));
            if (!target.IsAlive) return null;
            var walk = new HeapWalk(target, stack, Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>().Append(current), "stackclear walk");
            walk.Run();
            return walk.FoundRoot;
        }

        // census mark's singletons of the game it was given in, held weakly with their types' names
        private static readonly List<(WeakReference Ref, string Name)> CensusMarks = new List<(WeakReference, string)>();

        // In a method of its own, so no local of the caller's frame holds one of them
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int MarkCensus()
        {
            var bus = CurrentBus();
            if (bus != null && !SceneBuses.Any(w => ReferenceEquals(w.Target, bus))) SceneBuses.Add(new WeakReference(bus));
            CensusMarks.Clear();
            foreach (var singleton in Get<SingletonLifecycleService>()._singletonRepository.GetSingletons<object>())
            {
                CensusMarks.Add((new WeakReference(singleton), singleton.GetType().Name));
            }
            return CensusMarks.Count;
        }

        // flushpool's and flushfinalizer's recursion: frames written all the way down
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static long Paint(int depth)
        {
            long a = depth, b = depth * 3, c = depth * 7, d = depth * 11;
            return depth <= 0 ? a + b + c + d : Paint(depth - 1) + a + b + c + d;
        }

        // flushfinalizer's objects: each runs a recursion on the finalizer thread
        private class DeepFinalizer
        {
            public static int Ran;
            ~DeepFinalizer()
            {
                Paint(100);
                System.Threading.Interlocked.Increment(ref Ran);
            }
        }

        // This scene's event bus, or null where there's none to get: at the main menu every game seen counts as earlier
        private EventBus CurrentBus()
        {
            try { return Get<EventBus>(); }
            catch (Exception) { return null; }
        }

        // ordersdrop: EventOrderFix's entries for the registries of the earlier games still alive, taken out of both its
        // tables. In a method of its own, so no local of the caller's frame holds an earlier game when scenes collects
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int DropOrders()
        {
            var fix = HarmonyLib.AccessTools.TypeByName("BeaverBuddies.Fixes.EventOrderFix") ?? throw new Exception("no EventOrderFix");
            var current = Get<EventBus>();
            int dropped = 0;
            foreach (string name in new[] { "Orders", "Unordered" })
            {
                object table = HarmonyLib.AccessTools.Field(fix, name).GetValue(null);
                var remove = table.GetType().GetMethod("Remove");
                foreach (var weak in SceneBuses)
                {
                    if (weak.Target is EventBus bus && !ReferenceEquals(bus, current) && (bool)remove.Invoke(table, new object[] { bus._subscriptions })) dropped++;
                }
            }
            return dropped;
        }

        // cwtcheck's keys, made in a method of their own so no local of the caller's frame holds one
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> ProbeTable = new();
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> ProbeBackTable = new();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static (List<WeakReference>, List<WeakReference>, List<WeakReference>) CwtProbe(int n)
        {
            var inTable = new List<WeakReference>();
            var pointingBack = new List<WeakReference>();
            var alone = new List<WeakReference>();
            for (int i = 0; i < n; i++)
            {
                var key = new byte[64];
                ProbeTable.Add(key, new byte[64]);
                inTable.Add(new WeakReference(key));
                var backKey = new byte[64];
                ProbeBackTable.Add(backKey, new object[] { backKey });
                pointingBack.Add(new WeakReference(backKey));
                alone.Add(new WeakReference(new byte[64]));
            }
            return (inTable, pointingBack, alone);
        }

        // Each district map's centers; in the preview map, one that isn't the game's district there (a preview's own)
        // is marked p
        private string DistrictCenters()
        {
            var nodes = Get<Timberborn.Navigation.NodeIdService>();
            var regular = Get<Timberborn.Navigation.DistrictMap>();
            string Centers(Timberborn.Navigation.DistrictMap map) => string.Join(" ", map._districtCenters
                .Select(e => (c: nodes.IdToGrid(e.Key), p: map != regular && !(regular._districtCenters.TryGetValue(e.Key, out var d) && d == e.Value)))
                .OrderBy(e => e.c.x).ThenBy(e => e.c.y).ThenBy(e => e.c.z).Select(e => $"({e.c.x},{e.c.y},{e.c.z}){(e.p ? "p" : "")}"));
            return $"regular {Centers(regular)}; instant {Centers(Get<Timberborn.Navigation.InstantDistrictMap>())};"
                + $" preview {Centers(Get<Timberborn.Navigation.PreviewDistrictMap>())}";
        }

        private T Get<T>() where T : class =>
            _container.GetInstance<T>() ?? throw new Exception($"no {typeof(T).Name}");

        // What a harness event does on every machine
        internal static void RunReplayed(IReplayContext context, string command)
        {
            string[] a = command.Split(' ');
            switch (a[0])
            {
                case "finish":
                    foreach (BlockObject o in context.GetSingleton<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3]))))
                    {
                        o.GetComponent<Timberborn.ConstructionSites.ConstructionSite>()?.FinishNow();
                    }
                    break;
                case "pile":
                    context.GetSingleton<Timberborn.RecoveredGoodSystem.RecoveredGoodStackFactory>()
                        .Create(new Vector3Int(I(a[1]), I(a[2]), I(a[3])), new[] { new Timberborn.Goods.GoodAmount(a[4], I(a[5])) });
                    break;
                case "train":
                {
                    // The troops of the building there done training at once (Timber Empires' TroopTraining)
                    var workplace = context.GetSingleton<IBlockService>().GetObjectsAt(new Vector3Int(I(a[1]), I(a[2]), I(a[3])))
                        .Select(o => o.GetComponent<Timberborn.WorkSystem.Workplace>()).FirstOrDefault(w => w);
                    Type training = Type.GetType("TimberEmpires.Warriors.TroopTraining, TimberEmpires");
                    if (!workplace || training == null) return;
                    var getComponent = typeof(Timberborn.BaseComponentSystem.BaseComponent).GetMethods()
                        .First(m => m.Name == "GetComponent" && m.IsGenericMethod && m.GetParameters().Length == 0).MakeGenericMethod(training);
                    foreach (var worker in workplace.AssignedWorkers)
                    {
                        object component = getComponent.Invoke(worker, null);
                        training.GetMethod("TrainNow")?.Invoke(component, null);
                    }
                    Plugin.Log($"[Test] Trained {workplace.NumberOfAssignedWorkers} at {workplace.GameObject.name}");
                    break;
                }
            }
        }

        private static ReplayService Replay => SingletonManager.GetSingleton<ReplayService>() ?? throw new Exception("not in a multiplayer game");

        private static void Record(ReplayEvent replayEvent) => Replay.RecordEvent(replayEvent);
    }

    // A handler of entity deletions that does nothing: eventchurn's, standing in for a player's own panels
    class DeletionListener
    {
        [OnEvent]
        public void OnEntityDeleted(Timberborn.EntitySystem.EntityDeletedEvent entityDeletedEvent) { }
    }

    // "tool ... hover": each frame the build tool shows its preview where the harness left it, not at the pointer of a
    // copy playing behind other windows
    [HarmonyLib.HarmonyPatch(typeof(Timberborn.BlockObjectTools.BlockObjectTool), nameof(Timberborn.BlockObjectTools.BlockObjectTool.ProcessInput))]
    static class ToolHoverPatcher
    {
        internal static (Timberborn.BlockObjectTools.BlockObjectTool Tool, Placement Placement)? Held;

        // Only in the harness's copies: a player's game doesn't get a patch on the build tool's every frame
        static bool Prepare() => TestHarness.Active;

        static bool Prefix(Timberborn.BlockObjectTools.BlockObjectTool __instance, ref bool __result)
        {
            if (Held is not { } held || held.Tool != __instance) return true;
            __instance.PreviewCallback(new[] { held.Placement });
            __result = false;
            return false;
        }
    }

    [HarmonyLib.HarmonyPatch(typeof(Timberborn.BlockObjectTools.BlockObjectTool), nameof(Timberborn.BlockObjectTools.BlockObjectTool.Exit))]
    static class ToolHoverEndPatcher
    {
        static bool Prepare() => TestHarness.Active;

        static void Prefix() => ToolHoverPatcher.Held = null;
    }

    // Test copies don't open browser tabs on the Mac they run on: a link a dialog's OK or a button would open (the
    // troubleshooting page of a failed join, Discord for a desync report) is logged instead
    [HarmonyLib.HarmonyPatch(typeof(Timberborn.WebNavigation.UrlOpener), nameof(Timberborn.WebNavigation.UrlOpener.OpenUrl))]
    static class UrlOpenerPatcher
    {
        static bool Prepare() => TestHarness.Active;

        static bool Prefix(string url)
        {
            Plugin.Log($"Would open {url}");
            return false;
        }
    }
}

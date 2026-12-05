using Timberborn.CoreUI;
using Timberborn.Localization;
using Timberborn.SingletonSystem;
using UnityEngine;
using UnityEngine.Scripting;

namespace BeaverBuddies.Help
{
    /**
     * Says, at the main menu, that a launch option shortens the game's freezes, while it isn't in use.
     *
     * The game collects its garbage in one go, the whole game standing still meanwhile: a third of a second and more
     * in a big colony, and a host's freeze stops every player. Unity can spread that work over frames (incremental
     * collection), but only when told so as the game starts: by a line in its boot.config, or by the launch argument
     * "-gc-max-time-slice 3", which Steam's launch options pass and which no game update undoes. A mod can't turn it
     * on once the game runs, so this tells the player how to. Shown once per start of the game until the option is in
     * use or the player says not to (ShowIncrementalNotice, a setting, brings it back).
     */
    public class IncrementalNotice : IPostLoadableSingleton
    {
        public const string LaunchOption = "-gc-max-time-slice 3";

        private static bool _looked;

        private readonly DialogBoxShower _dialogBoxShower;
        private readonly Settings _settings;

        public IncrementalNotice(DialogBoxShower dialogBoxShower, Settings settings)
        {
            _dialogBoxShower = dialogBoxShower;
            _settings = settings;
        }

        public static bool InUse => GarbageCollector.isIncremental;

        public void PostLoad()
        {
            if (_looked) return;
            _looked = true;
            Plugin.Log($"Incremental garbage collection is {(InUse ? "on" : $"off (the launch option {LaunchOption} turns it on)")}");
            if (InUse || !Settings.ShouldShowIncrementalNotice) return;
            ILoc loc = _dialogBoxShower._loc;
            Plugin.Log("Showing the tip about the launch option");
            _dialogBoxShower.Create()
                .SetMessage(loc.T("BeaverBuddies.Incremental.Message", LaunchOption))
                .SetConfirmButton(() =>
                {
                    GUIUtility.systemCopyBuffer = LaunchOption;
                    Plugin.Log("The launch option for incremental garbage collection copied");
                }, loc.T("BeaverBuddies.Incremental.Copy"))
                .SetCancelButton(() => { }, loc.T("BeaverBuddies.Incremental.Later"))
                .SetInfoButton(() =>
                {
                    _settings.ShowIncrementalNotice.SetValue(false);
                    Plugin.Log("The tip about the launch option won't be shown again");
                }, loc.T("BeaverBuddies.Incremental.Never"))
                .Show();
        }
    }
}

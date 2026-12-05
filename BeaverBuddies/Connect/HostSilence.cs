using System;
using Timberborn.CoreUI;
using UnityEngine;
using UnityEngine.UIElements;

namespace BeaverBuddies.Connect
{
    /**
     * On a client, says so when nothing has come from the host for a while.
     * A connection can go quiet without ever closing (a Steam or WebRTC
     * session that stalls), and the game would only stand still. The box
     * goes away by itself once the host is heard from again.
     */
    public class HostSilence
    {
        // The host sends something every couple of seconds, paused too (see
        // PlayerPresence), so this is well past a slow frame or a save
        public const double SilentSeconds = 15;

        private readonly DialogBoxShower _shower;
        private readonly Action _leave;
        private DialogBox _box;
        private Label _message;
        private int _shownSeconds = -1;
        // Waiting was picked: not again until the host has been heard from
        private bool _dismissed;
        // The game's own thread polls the connection, so a long frame (a map
        // loading) is silence that isn't the host's
        private const float StallSeconds = 2;
        private const float StallGraceSeconds = 4;
        private float _lastUpdate = -1;
        private float _graceUntil;

        /**
         * A guest loading a save of the host's (a resync's, or a join's reload): the host loads the same save meanwhile,
         * longer when its game is bigger or it keeps an earlier one in memory, and is quiet until it's in. In the group's
         * games the host was back 5 to 13 s before its guests. Not silence until the host is heard from again, for half a
         * minute from the end of this copy's own load, past which a host gone during its load is said to be quiet as ever.
         */
        public static void LoadBegins()
        {
            _loading = true;
            _loadedAt = -1;
        }
        private static bool _loading;
        // When this copy's own load ended: its first update since it began
        private static float _loadedAt = -1;
        private const float AfterLoadSeconds = 30;

        public HostSilence(DialogBoxShower shower, Action leave)
        {
            _shower = shower;
            _leave = leave;
        }

        public void Update(double secondsSinceHeard)
        {
            float now = Time.realtimeSinceStartup;
            if (_loading)
            {
                if (_loadedAt < 0) _loadedAt = now;
                // Heard from since (the host is in its game too), or waited long enough
                if (secondsSinceHeard >= 2 && now - _loadedAt < AfterLoadSeconds) return;
                _loading = false;
            }
            // The first update comes right after the map loaded, a long frame nobody saw
            if (_lastUpdate < 0 || now - _lastUpdate > StallSeconds) _graceUntil = now + StallGraceSeconds;
            _lastUpdate = now;
            if (now < _graceUntil && _box == null) return;
            if (secondsSinceHeard < SilentSeconds)
            {
                if (_box != null) Plugin.Log("Heard from the host again");
                _dismissed = false;
                Close();
                return;
            }
            if (_dismissed) return;
            // Closed some other way, like the scene going
            if (_box != null && _box._root?.panel == null) _box = null;
            if (_box == null) Show();
            int seconds = (int)secondsSinceHeard;
            if (seconds == _shownSeconds || _message == null) return;
            _shownSeconds = seconds;
            _message.text = _shower._loc.T("BeaverBuddies.Client.HostSilent", seconds);
        }

        public void Close()
        {
            if (_box == null) return;
            if (_box._root?.panel != null)
            {
                // Another box went on top of it meanwhile; it can't be popped from under that
                try { _box.Close(); }
                catch (ArgumentException) { _box._root.RemoveFromHierarchy(); }
            }
            _box = null;
            _message = null;
            _shownSeconds = -1;
        }

        private void Show()
        {
            Plugin.Log($"Nothing from the host for {SilentSeconds} s");
            _box = _shower.Create()
                .SetMessage("")
                .SetConfirmButton(() =>
                {
                    _box = null;
                    Plugin.Log("Leaving the game: the host went quiet");
                    _leave();
                }, _shower._loc.T("BeaverBuddies.Client.HostSilent.Leave"))
                .SetCancelButton(() =>
                {
                    _box = null;
                    _dismissed = true;
                }, _shower._loc.T("BeaverBuddies.Client.HostSilent.Wait"))
                .Show();
            _message = _box._root.Q<Label>("Message");
        }
    }
}

using HarmonyLib;
using System;
using System.Collections;
using Timberborn.GameSaveRepositorySystem;
using Timberborn.GameSceneLoading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BeaverBuddies.Connect
{
    /**
     * A saved game's load from a game, in a Co-op game, made through an empty scene: the game's scene unloaded into an
     * empty one made for it, Unity's unused assets unloaded and the heap collected, and only then the save loaded. A load
     * straight from one game to the next leaves the game it replaced alive about four times in five until the load after,
     * 1.5 GB on a big save, as the collector scans thread stacks conservatively and worker threads keep pointers into the
     * game they last worked on; through an empty scene it doesn't. The host's Start, its resyncs and joins' reloads, and a
     * guest's reloads all come this way. Loads from the main menu, and in a game alone, are left as the game makes them.
     */
    [HarmonyPatch(typeof(GameSceneLoader), nameof(GameSceneLoader.StartSaveGame))]
    static class LoadThroughEmptyScene
    {
        // Set while the load itself goes through, after the empty scene
        private static bool _passing;
        private static int _hops;

        static bool Prefix(GameSceneLoader __instance, SaveReference saveReference)
        {
            if (_passing || IO.EventIO.IsNull) return true;
            // Only from a game (scene 2): from the main menu there's no game to leave behind
            if (SceneManager.GetActiveScene().buildIndex != 2) return true;
            // What this game is made of, to be taken apart once the next one is in (see ReplacedGame)
            ReplacedGame.List();
            ServerHostingUtils.GetMonoBehaviour(__instance._sceneLoader).StartCoroutine(Through(__instance, saveReference));
            return false;
        }

        private static IEnumerator Through(GameSceneLoader loader, SaveReference save)
        {
            var game = SceneManager.GetActiveScene();
            var empty = SceneManager.CreateScene($"BeaverBuddies between games {++_hops}");
            SceneManager.SetActiveScene(empty);
            Plugin.Log($"Loading {save.SaveName} through an empty scene");
            yield return SceneManager.UnloadSceneAsync(game);
            yield return UnityEngine.Resources.UnloadUnusedAssets();
            GC.Collect();
            yield return null;
            _passing = true;
            try { loader.StartSaveGame(save); }
            finally { _passing = false; }
        }
    }
}

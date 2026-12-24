using System;
using UnityEngine;

namespace ReplaySystem
{
    // Values are also persisted in pending animation requests and compiled into caller plugins.
    public enum ToyPlaybackMode
    {
        /// <summary>Include both existing toys and later spawns.</summary>
        All = 0,
        /// <summary>Bind matching live toys and create virtual copies for missing ones.</summary>
        ReuseExisting = 1,
        /// <summary>Only spawn toys created after the beginning of the take, even in a subclip.</summary>
        NewOnly = 2,
        /// <summary>Skip recorded toys and their effects, including speaker audio.</summary>
        Ignore = 3
    }

    /// <summary>Server plugin entry points. Call on the game thread.</summary>
    public static partial class ReplayApi
    {
        // Preserve the original method signature for already compiled plugins.
        public static int Play(string name, bool restore, double startSeconds, double? endSeconds,
            double speed, bool liveFire, Action<int> onCompleted) =>
            Play(name, restore, startSeconds, endSeconds, speed, liveFire, onCompleted, true);

        public static int Play(string name, bool restore, double startSeconds, double? endSeconds,
            double speed, bool liveFire, Action<int> onCompleted, bool animationMode) =>
            StartAnimation(name, restore, startSeconds, endSeconds, speed, liveFire, onCompleted, animationMode);

        public static int Play(string name, bool restore, double startSeconds, double? endSeconds,
            double speed, bool liveFire, Action<int> onCompleted, bool animationMode, bool resetSeed) =>
            StartAnimation(name, restore, startSeconds, endSeconds, speed, liveFire, onCompleted, animationMode, resetSeed);

        public static int StartAnimation(string name, bool restore, double startSeconds, double? endSeconds,
            double speed, bool liveFire, Action<int> onCompleted, bool animationMode, bool resetSeed) =>
            StartAnimation(name, restore, startSeconds, endSeconds, speed, liveFire, onCompleted, animationMode,
                resetSeed, ToyPlaybackMode.All, 0);

        /// <summary>
        /// Play on the current map unless resetSeed requests a different round.
        /// Animation mode leaves the live scene and original pickups alone. Actors and
        /// replay items are always removed. In full scene mode, restore=false leaves
        /// doors and scene presentation at the final frame. Set liveFire=false for
        /// display only. Player damage, deaths, SCP-914 transfers and inventory
        /// changes are never rolled back by restore. The optional callback
        /// runs after cleanup on natural completion only.
        /// </summary>
        public static int Play(string name, bool restore = true, double startSeconds = 0,
            double? endSeconds = null, double speed = 1, bool liveFire = true, Action<int> onCompleted = null,
            bool animationMode = true, bool resetSeed = false,
            ToyPlaybackMode toyMode = ToyPlaybackMode.All, int dummyMode = 0) =>
            StartAnimation(name, restore, startSeconds, endSeconds, speed, liveFire, onCompleted, animationMode, resetSeed,
                toyMode, dummyMode);

        /// <summary>
        /// By default play at recorded world coordinates regardless of seed.
        /// resetSeed=true restarts the round only on a seed mismatch. The queued
        /// playback survives a process restart, managed callbacks do not.
        /// ReuseExisting matches initial toys against the live map. Dummy mode 0 follows
        /// the recording only, 1 permits live damage until the next recorded role assignment.
        /// </summary>
        public static int StartAnimation(string name, bool restore = true, double startSeconds = 0,
            double? endSeconds = null, double speed = 1, bool liveFire = true, Action<int> onCompleted = null,
            bool animationMode = true, bool resetSeed = false,
            ToyPlaybackMode toyMode = ToyPlaybackMode.All, int dummyMode = 0) =>
            StartAnimation(name, (Bounds[])null, restore, startSeconds, endSeconds, speed, liveFire,
                onCompleted, animationMode, resetSeed, toyMode, dummyMode);

        /// <summary>Clip playback to a union of world boxes. A recorded region cannot be expanded.</summary>
        public static int StartAnimation(string name, Bounds[] areas, bool restore = true, double startSeconds = 0,
            double? endSeconds = null, double speed = 1, bool liveFire = true, Action<int> onCompleted = null,
            bool animationMode = true, bool resetSeed = false, ToyPlaybackMode toyMode = ToyPlaybackMode.All, int dummyMode = 0) =>
            StartAnimation(name, new ReplayOptions
            {
                Areas = areas, Restore = restore, StartSeconds = startSeconds, EndSeconds = endSeconds, Speed = speed,
                LiveFire = liveFire, OnCompleted = onCompleted, AnimationMode = animationMode, ResetSeed = resetSeed,
                ToyMode = toyMode, DummyMode = (DummyPlaybackMode)dummyMode
            });

        /// <summary>Start a regional recording. Both opposite corners are in world coordinates.</summary>
        public static void StartRecording(string name, Vector3 corner1, Vector3 corner2)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Missing take name", nameof(name));
            Director.Record(name, new ReplayArea(corner1, corner2));
        }

        public static void StopRecording() => Director.StopRecording();

        /// <summary>Further restrict a full or regional take to the selected world volume.</summary>
        public static int StartAnimation(string name, Vector3 corner1, Vector3 corner2,
            bool restore = true, double startSeconds = 0, double? endSeconds = null, double speed = 1,
            bool liveFire = true, Action<int> onCompleted = null, bool animationMode = true, bool resetSeed = false,
            ToyPlaybackMode toyMode = ToyPlaybackMode.All, int dummyMode = 0)
        {
            return Start(name, new ReplayOptions
            {
                Restore = restore, StartSeconds = startSeconds, EndSeconds = endSeconds, Speed = speed,
                LiveFire = liveFire, OnCompleted = onCompleted, AnimationMode = animationMode, ResetSeed = resetSeed,
                ToyMode = toyMode, DummyMode = (DummyPlaybackMode)dummyMode
            }, new ReplayArea(corner1, corner2));
        }

        /// <summary>Start an independent instance. The options and boxes are copied on entry.</summary>
        public static int StartAnimation(string name, ReplayOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            return Start(name, options, ReplayArea.From(options.Areas));
        }

        static int Start(string name, ReplayOptions options, ReplayArea area)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Missing take name", nameof(name));
            ValidateModes(options.ToyMode, (int)options.DummyMode);
            return Director.StartAnimation(name, options, area);
        }

        /// <summary>Start a full-map take and its raw NPR companion.</summary>
        public static void StartRecording(string name) => StartRecording(name, (Bounds[])null);

        /// <summary>Record the union of world-space bounds. Null selects the full map.</summary>
        public static void StartRecording(string name, Bounds[] areas)
        {
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Missing take name", nameof(name));
            Director.Record(name, ReplayArea.From(areas));
        }

        internal static void ValidateModes(ToyPlaybackMode toyMode, int dummyMode)
        {
            if (!Enum.IsDefined(typeof(ToyPlaybackMode), toyMode))
                throw new ArgumentOutOfRangeException(nameof(toyMode));
            if (dummyMode != 0 && dummyMode != 1) throw new ArgumentOutOfRangeException(nameof(dummyMode));
        }

        public static bool IsPlaying(int id) => Director.HasPlayback(id);
        public static bool Stop(int id) => Director.StopPlayback(id);
    }
}

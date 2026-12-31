using System;

// These fields are assigned only by the self-tests (which are not part of the product build).
#pragma warning disable 0649

namespace Ddo.Engine
{
    /// <summary>
    /// Knobs the product never changes but the self-tests do, so the tests can run without touching
    /// the real %APPDATA%, the real Dolphin, the real UDP port or the real disc.
    /// </summary>
    internal sealed class EngineOptions
    {
        /// <summary>
        /// True: the private profile has a GCI-folder memory card in slot A (CONTRACTS 11.3, DESIGN
        /// 7.7.6). False: no memory card at all - what the menu research asks for in
        /// CONTRACT-REQUESTS.md ("no memory card, not a GCI folder"). One switch, so the lead's
        /// decision is a one-word change here.
        /// </summary>
        public bool MemoryCard = true;

        /// <summary>Folder that plays the part of %APPDATA%. Null = the real one.</summary>
        public string AppDataRoot;

        /// <summary>UDP port Dolphin's XLink adapter talks to. Fixed in Dolphin; tests use another.</summary>
        public int DolphinUdpPort = Proto.DolphinPort;

        /// <summary>Folders searched for Dolphin after "remembered" and "beside the app". Null = the usual places.</summary>
        public string[] DolphinSearchDirs;

        /// <summary>
        /// The player's normal Dolphin user folder(s), tried in order, READ ONLY (controller settings
        /// are copied from the first that has a Config folder). Null = work it out the way Dolphin does.
        /// </summary>
        public string[] NormalDolphinUserDirs;

        /// <summary>Free bytes on the drive that holds a folder. Null = ask Windows.</summary>
        public Func<string, long> FreeSpace;

        /// <summary>
        /// Free space wanted before extracting: the unpacked game is about 491 MB, plus working
        /// copies of the patched files and some air.
        /// </summary>
        public long RequiredFreeBytes = 700L * 1024 * 1024;

        /// <summary>How long a polite "please close" gets before the game is stopped by force.</summary>
        public int PoliteStopMs = 3000;

        /// <summary>How long Dispose() waits (real time) for a polite close before forcing.</summary>
        public int DisposeStopMs = 1500;

        /// <summary>Longest a DolphinTool header call may take.</summary>
        public int HeaderTimeoutMs = 30000;

        /// <summary>Longest a DolphinTool extract call may take.</summary>
        public int ExtractTimeoutMs = 15 * 60 * 1000;

        /// <summary>Size the unpacked game is expected to reach; only used for the progress bar.</summary>
        public long ExpectedExtractBytes = 491L * 1000 * 1000;

        /// <summary>Called between patch-file commits; a test throws from it to fake a power cut.</summary>
        public Action<int> PatchFaultHook;

        /// <summary>
        /// False: pressing Escape in the game does nothing; the app ends the game. True: it ends the
        /// game at once, without a question. Alt+Enter leaves full screen either way.
        /// </summary>
        public bool EscapeStopsGame;
    }
}

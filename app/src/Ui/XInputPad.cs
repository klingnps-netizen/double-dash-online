using System;
using System.Runtime.InteropServices;

namespace Ddo.Ui
{
    /// <summary>
    /// Reads Xbox-style controllers through Windows' own XInput (xinput1_4.dll, with the older
    /// xinput9_1_0.dll as a fallback). All connected controllers are merged into one reading, so
    /// whichever controller the player picks up works. A controller slot that is empty is only
    /// looked at again once a second, because asking Windows about empty slots is slow.
    /// </summary>
    internal sealed class XInputPad
    {
        private const int MaxPads = 4;
        private const uint ErrorSuccess = 0;
        private const int RescanMs = 1000;
        private const ushort DpadUp = 0x0001;
        private const ushort DpadDown = 0x0002;
        private const ushort DpadLeft = 0x0004;
        private const ushort DpadRight = 0x0008;
        private const ushort ButtonA = 0x1000;
        private const ushort ButtonB = 0x2000;
        private const ushort ButtonX = 0x4000;
        private const ushort ButtonY = 0x8000;

#pragma warning disable 0649
        [StructLayout(LayoutKind.Sequential)]
        private struct GamepadState
        {
            public uint PacketNumber;
            public ushort Buttons;
            public byte LeftTrigger;
            public byte RightTrigger;
            public short ThumbLX;
            public short ThumbLY;
            public short ThumbRX;
            public short ThumbRY;
        }
#pragma warning restore 0649

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint GetState14(uint index, out GamepadState state);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint GetState910(uint index, out GamepadState state);

        private readonly IClock clock;
        private readonly bool[] present = new bool[MaxPads];
        private readonly long[] nextScanAt = new long[MaxPads];
        private int library;   // 0 = xinput1_4, 1 = xinput9_1_0, 2 = none

        public XInputPad(IClock clock)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            this.clock = clock;
        }

        /// <summary>False once neither XInput library could be loaded on this PC.</summary>
        public bool Available { get { return library < 2; } }

        /// <summary>Never throws. Connected is false when no controller is plugged in.</summary>
        public PadSample Read()
        {
            PadSample sample = new PadSample();
            if (library >= 2) return sample;
            long now = clock.NowMs;
            for (int i = 0; i < MaxPads; i++)
            {
                if (!present[i] && now < nextScanAt[i]) continue;
                GamepadState state;
                if (!TryGet(i, out state))
                {
                    present[i] = false;
                    nextScanAt[i] = now + RescanMs;
                    continue;
                }
                present[i] = true;
                sample.Connected = true;
                ushort buttons = state.Buttons;
                sample.Up |= (buttons & DpadUp) != 0;
                sample.Down |= (buttons & DpadDown) != 0;
                sample.Left |= (buttons & DpadLeft) != 0;
                sample.Right |= (buttons & DpadRight) != 0;
                sample.A |= (buttons & ButtonA) != 0;
                sample.B |= (buttons & ButtonB) != 0;
                sample.X |= (buttons & ButtonX) != 0;
                sample.Y |= (buttons & ButtonY) != 0;
                double sx = Normalise(state.ThumbLX);
                double sy = Normalise(state.ThumbLY);
                if (Math.Abs(sx) > Math.Abs(sample.StickX)) sample.StickX = sx;
                if (Math.Abs(sy) > Math.Abs(sample.StickY)) sample.StickY = sy;
            }
            return sample;
        }

        private static double Normalise(short raw)
        {
            return raw < 0 ? raw / 32768.0 : raw / 32767.0;
        }

        private bool TryGet(int index, out GamepadState state)
        {
            state = new GamepadState();
            while (library < 2)
            {
                try
                {
                    uint result = library == 0 ? GetState14((uint)index, out state) : GetState910((uint)index, out state);
                    return result == ErrorSuccess;
                }
                catch (DllNotFoundException)
                {
                    library++;
                }
                catch (EntryPointNotFoundException)
                {
                    library++;
                }
            }
            return false;
        }
    }
}

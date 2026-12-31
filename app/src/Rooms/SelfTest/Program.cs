using System;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>Entry point of Rooms.SelfTest.exe. In-memory only: no sockets, no outside host, no Dolphin.</summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            TestRunner t = new TestRunner("rooms");
            CodeTests.Register(t);
            RoomTests.Register(t);
            RaceTests.Register(t);
            FuzzTests.Register(t);
            return t.Run(args);
        }
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace LingServe
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == Auth.UacArg) return Auth.ElevatedChild();
            Home.Init();
            Events.Init();
            bool createdNew = false;
            Mutex single = null;
            // Another account or session already owning the name also means "already running".
            try { single = new Mutex(true, "Global\\LingServeEngine-" + Home.Root.ToLowerInvariant().Replace('\\', '_').Replace(':', '_'), out createdNew); }
            catch (UnauthorizedAccessException) { }
            using (var mutex = single)
            {
                if (!createdNew) return 2;
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Events.Error("-", "engine", "unhandled: " + e.ExceptionObject);
                var engine = new Engine();
                try { engine.Start(); }
                catch (Exception e) { Events.Error("-", "engine", "startup failed: " + e); return 1; }
                int n = 0;
                while (!engine.Quit)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    try { engine.Tick(n++); }
                    catch (Exception e) { Events.Error("-", "engine", "tick failed: " + e.Message); }
                    int spent = (int)((Stopwatch.GetTimestamp() - t0) * 1000 / Stopwatch.Frequency);
                    Thread.Sleep(Math.Max(50, 1000 - spent));
                }
                engine.Shutdown();
            }
            return 0;
        }
    }
}

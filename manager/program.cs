// Entry point: single-instance lock, config load, manager start, WinForms loop.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace StrataManager
{
  internal static class Program
  {
    [STAThread]
    static int Main()
    {
        // --instance <name> is for a second headless/dev instance on other ports
        // (tests, self-check while the desktop manager is open): the default
        // single-instance lock stays exactly as before
        string instance = ArgValue("--instance");
        using (Mutex mu = new Mutex(false, "StrataModelManager.SingleInstance" +
            (instance.Length > 0 ? "." + instance : ""))) {
          bool owns;
          try { owns = mu.WaitOne(0); }
          catch (AbandonedMutexException) {
            // the previous instance was killed mid-run: the mutex is ours now
            owns = true;
            Console.Error.WriteLine("[!] previous manager instance left the mutex abandoned, taking over");
          }
          if (!owns) {
            MessageBox.Show("Strata Manager is already running.", "Strata Model Manager");
            return 1;
          }
          string dir = AppDir();
          Config c = Loader.LoadConfig(Path.Combine(dir, "router.json"));
          bool headless = false;
          bool startTray = false;
          string[] argv = Environment.GetCommandLineArgs();
          // --self-check: validate the config and the generated launch lines without
          // touching ports or spawning the strata CLI
          if (argv.Length > 1 && argv[1] == "--self-check") return SelfCheck(c);
          for (int i = 1; i < argv.Length; i++) {
            int n;
            if (argv[i] == "--no-ui") headless = true;
            else if (argv[i] == "--tray" || argv[i] == "--minimized") startTray = true;
            else if (argv[i] == "--port" && i + 1 < argv.Length && int.TryParse(argv[i + 1], out n)) c.PublicPort = n;
            else if (argv[i] == "--engine-port" && i + 1 < argv.Length && int.TryParse(argv[i + 1], out n)) c.EnginePort = n;
          }
          if (c.Error.Length > 0) Console.Error.WriteLine("[!] " + c.Error);
          Manager m = new Manager(c);
          m.Start();
          if (headless) {
            ManualResetEvent ev = new ManualResetEvent(false);
            AppDomain.CurrentDomain.ProcessExit += delegate(object s, EventArgs e) { m.Shutdown(); };
            ev.WaitOne();
            return 0;
          }
          Application.EnableVisualStyles();
          Application.SetCompatibleTextRenderingDefault(false);
          try { Application.Run(new MainForm(m, startTray)); }
          finally { m.Shutdown(); }
          return 0;
        }
    }

    // offline validation: config errors, duplicate ids/presets, canonical family mismatch,
    // engine port clash with the public port, and what each model would actually launch
    private static int SelfCheck(Config c)
    {
      List<string> errs = new List<string>();
      if (c.Error.Length > 0) errs.Add(c.Error);
      HashSet<string> ids = new HashSet<string>();
      HashSet<string> presets = new HashSet<string>();
      foreach (Spec s in c.Models) {
        if (!ids.Add(s.Id)) errs.Add("duplicate model id: " + s.Id);
        if (!presets.Add(s.Preset)) errs.Add("duplicate preset: " + s.Preset + " (" + s.Id + ")");
        string want = Manager.CanonicalFor(LaunchSpec.FromArgs(s.Launch).Model);
        if (want.Length > 0 && s.Canonical != want)
          errs.Add("canonical mismatch: " + s.Id + " says " + s.Canonical + ", card model gives " + want);
      }
      if (c.EnginePort == c.PublicPort) errs.Add("engine_port equals public_port (" + c.PublicPort + ")");
      int listening = 0;
      try {
        foreach (System.Net.IPAddress a in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())) {
          try {
            System.Net.Sockets.Socket s = new System.Net.Sockets.Socket(a.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try { s.Connect(new System.Net.IPEndPoint(a, c.PublicPort)); listening++; } finally { s.Close(); }
          } catch { }
        }
      } catch { }
      if (listening > 0)
        errs.Add("public_port " + c.PublicPort + " is already in use: start the manager with --port <free port>");
      Manager m = new Manager(c);
      foreach (Spec s in c.Models) {
        string args = m.Eng.BuildArgs(s, false);
        if (!args.Contains("--port " + c.EnginePort)) errs.Add("launch line has no engine port: " + s.Id);
        if (!args.Contains("--access " + c.EngineAccess)) errs.Add("launch line has no access flag: " + s.Id);
      }
      Console.WriteLine("self-check: " + c.Models.Count + " models, public :" + c.PublicPort +
        ", engine :" + c.EnginePort + ", groups " + m.Groups.Count);
      foreach (string e in errs) Console.Error.WriteLine("[!] " + e);
      Console.WriteLine(errs.Count == 0 ? "self-check ok" : "self-check: " + errs.Count + " problem(s)");
      return errs.Count == 0 ? 0 : 1;
    }

    private static string ArgValue(string name)
    {
      string[] argv = Environment.GetCommandLineArgs();
      for (int i = 1; i + 1 < argv.Length; i++)
        if (argv[i] == name) return argv[i + 1];
      return "";
    }

    private static string AppDir()
    {
      string dir = Path.GetDirectoryName(typeof(Program).Assembly.Location);
      return string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
    }
  }
}

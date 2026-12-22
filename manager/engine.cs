// Engine control: strata CLI calls, HTTP probes, metrics, GPUs, clock lock.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace StrataManager
{
  internal sealed class ProbeResult
  {
    public string Id;
    public int Context;
    public bool Loaded;
    public bool Image;
  }

  internal sealed class OpResult
  {
    public bool Ok;
    public string Message = "";
    public int Seconds;
    // launch reported `reused:true`: the CLI returned success for an already
    // running profile; a failed readiness check may retry with a fresh start
    public bool Reused;
  }

  internal sealed class Engine
  {
    private readonly Config cfg;
    public string ApiKey;
    // A stop that arrives while `launch` is still loading must abort that load
    // instead of waiting for it behind swapGate. AbortStart bumps this generation
    // and kills the running CLI; a start captured under an older generation exits.
    private readonly object procGate = new object();
    private long startGeneration;
    private Process launchProcess;

    public Engine(Config c) { cfg = c; ApiKey = Loader.ReadApiKey(c.ApiKeyFile); }

    public void ReloadKey() { ApiKey = Loader.ReadApiKey(cfg.ApiKeyFile); }

    public int RunCli(string args, int timeoutMs, out string stdout, out string stderr)
    {
      string key = ApiKey;
      return RunCliNamed(cfg.StrataCmd, args, timeoutMs,
        key != null ? "STRATA_SERVER_KEY" : null, key, out stdout, out stderr);
    }

    private HttpWebRequest New(string url, string method, int timeoutMs)
    {
      HttpWebRequest r = (HttpWebRequest)WebRequest.Create(url);
      r.Method = method;
      r.Timeout = timeoutMs;
      r.ReadWriteTimeout = timeoutMs;
      r.KeepAlive = true;
      if (ApiKey != null) r.Headers["Authorization"] = "Bearer " + ApiKey;
      return r;
    }

    private string Body(HttpWebRequest r, out int status)
    {
      status = 0;
      try {
        using (HttpWebResponse res = (HttpWebResponse)r.GetResponse())
        using (Stream st = res.GetResponseStream())
        using (StreamReader sr = new StreamReader(st)) { status = (int)res.StatusCode; return sr.ReadToEnd(); }
      } catch (WebException) { return null; }
      catch (Exception) { return null; }
    }

    public ProbeResult Probe(int port)
    {
      int status;
      string body = Body(New("http://127.0.0.1:" + port + "/v1/models", "GET", 1500), out status);
      if (body == null) return null;
      try {
        Dictionary<string, object> d = Json.Parse(body);
        List<object> data = Json.List(Json.Get(d, "data"));
        // a running engine can report an empty catalog while it is not loaded (or
        // after an internal unload): /health still tells us the process is there,
        // so the worker stops it instead of letting launch --restart reuse it
        if (data.Count == 0) return ProbeHealth(port);
        Dictionary<string, object> m = Json.Dict(data[0]);
        if (m == null) return null;
        ProbeResult p = new ProbeResult();
        p.Id = Json.Str(m, "id", "");
        Dictionary<string, object> meta = Json.Dict(Json.Get(m, "meta"));
        if (meta != null) p.Context = Json.Int(meta, "n_ctx", 0);
        Dictionary<string, object> st = Json.Dict(Json.Get(m, "status"));
        if (st != null) p.Loaded = Json.Str(st, "value", "") == "loaded";
        Dictionary<string, object> arch = Json.Dict(Json.Get(m, "architecture"));
        if (arch != null) p.Image = Json.Has(arch, "input_modalities", "image");
        return p;
      } catch { return null; }
    }

    // /health answers even when /v1/models is empty: loaded:false means the
    // process is alive but no model is serving, which must not look like "no engine"
    private ProbeResult ProbeHealth(int port)
    {
      int status;
      string body = Body(New("http://127.0.0.1:" + port + "/health", "GET", 1500), out status);
      if (body == null) return null;
      try {
        Dictionary<string, object> h = Json.Parse(body);
        if (h == null) return null;
        ProbeResult p = new ProbeResult();
        p.Id = Json.Str(h, "model", "");
        p.Context = Json.Int(h, "max_context", 0);
        p.Loaded = Json.Bool(h, "loaded", false);
        p.Image = Json.Bool(h, "images", false);
        return p;
      } catch { return null; }
    }

    public Dictionary<string, object> Metrics(int port)
    {
      int status;
      string body = Body(New("http://127.0.0.1:" + port + "/metrics", "GET", 2500), out status);
      if (body == null) return null;
      try { return Json.Parse(body); } catch { return null; }
    }

    public Dictionary<string, object> StatusCli()
    {
      string so, se;
      RunCli("launch --status --output json", 10000, out so, out se);
      try { return Json.Parse(so); } catch { return null; }
    }

    public Dictionary<string, object> RuntimeStatus(string profile)
    {
      string so, se;
      RunCli("runtime status --profile " + profile + " --output json", 10000, out so, out se);
      try { return Json.Parse(so); } catch { return null; }
    }

    public long StartGeneration() { lock (procGate) return startGeneration; }

    private bool Aborted(long generation) { lock (procGate) return generation != startGeneration; }

    public void AbortStart()
    {
      Process p;
      lock (procGate) { startGeneration++; p = launchProcess; }
      if (p != null) KillTree(p);
    }

    public OpResult Start(string preset)
    {
      return Start(preset, StartGeneration());
    }

    public OpResult Start(string preset, long generation)
    {
      if (string.IsNullOrEmpty(preset)) {
        OpResult bad = new OpResult();
        bad.Message = "preset is empty";
        return bad;
      }
      string args = "launch --preset " + preset + " --port " + cfg.EnginePort +
        " --access " + cfg.EngineAccess + " --yes --no-tui --restart --output json";
      return StartWithArgs(args, generation);
    }

    // starts a model from its saved launch list (falls back to --preset when empty)
    public OpResult Start(Spec spec)
    {
      return Start(spec, StartGeneration());
    }

    public OpResult Start(Spec spec, long generation)
    {
      if (spec == null) return Start((string)null, generation);
      if (spec.Launch == null || spec.Launch.Count == 0) return Start(spec.Preset, generation);
      return StartWithArgs(BuildArgs(spec, false), generation);
    }

    private OpResult StartWithArgs(string args, long generation)
    {
      OpResult r = StartOnce(args, generation);
      if (Aborted(generation)) return r;
      if (!r.Ok && r.Reused) {
        // launch reused a running profile that never reported ready: stop it and
        // try one fresh start instead of reporting the same failure forever
        Stop();
        if (Aborted(generation)) return r;
        OpResult retry = StartOnce(args, generation);
        retry.Seconds += r.Seconds;
        retry.Message = retry.Ok ? "ready after retry" : retry.Message;
        return retry;
      }
      return r;
    }

    private OpResult StartOnce(string args, long generation)
    {
      OpResult r = new OpResult();
      if (Aborted(generation)) { r.Message = "cancelled"; return r; }
      Stopwatch sw = Stopwatch.StartNew();
      string so, se;
      int code = RunCliTracked(args, 240000, generation, out so, out se);
      r.Seconds = (int)sw.Elapsed.TotalSeconds;
      if (Aborted(generation)) { r.Message = "cancelled"; return r; }
      bool ok, reused;
      string error;
      ParseLaunchResult(code, so, se, out ok, out reused, out error);
      r.Reused = reused;
      if (!ok) {
        r.Ok = false;
        r.Message = error;
        return r;
      }
      int readySeconds = Math.Max(10, Math.Min(600, cfg.StartReadyTimeoutSeconds));
      ProbeResult p = WaitReady(readySeconds * 1000, generation);
      if (Aborted(generation)) { r.Message = "cancelled"; return r; }
      if (p == null) {
        r.Ok = false;
        r.Message = "engine did not become ready in " + readySeconds + "s" +
          (reused ? " (launch reused a running profile)" : "");
        return r;
      }
      r.Ok = true;
      r.Message = "ready";
      return r;
    }

    // Turn the CLI envelope into a short UI/log message. Never pass the raw
    // {"schema_version":...,"ok":true,"reused":true,...} JSON to the dashboard.
    internal static void ParseLaunchResult(int code, string stdout, string stderr,
      out bool ok, out bool reused, out string error)
    {
      ok = code == 0;
      reused = false;
      error = "";
      Dictionary<string, object> d = Json.Parse(stdout);
      if (d != null) {
        bool jsonOk = Json.Bool(d, "ok", true);
        reused = Json.Bool(d, "reused", false);
        Dictionary<string, object> err = Json.Dict(Json.Get(d, "error"));
        if (err != null) {
          string msg = Json.Str(err, "message", "");
          int ec = Json.Int(err, "code", 0);
          if (msg.Length > 0) error = (ec != 0 ? "code " + ec + ": " : "") + msg;
        }
        if (!jsonOk) ok = false;
      }
      if (code != 0) ok = false;
      if (!ok && error.Length == 0) {
        string raw = (stderr ?? "").Trim();
        if (raw.Length == 0) raw = (stdout ?? "").Trim();
        error = Trim(raw, 300);
      }
      if (ok) error = "";
    }

    // `strata launch ... --plan` for the card editor: returns the JSON report in Message
    public OpResult Plan(Spec spec)
    {
      OpResult r = new OpResult();
      Stopwatch sw = Stopwatch.StartNew();
      string so, se;
      int code = RunCli(BuildArgs(spec, true), 180000, out so, out se);
      r.Seconds = (int)sw.Elapsed.TotalSeconds;
      r.Ok = code == 0;
      r.Message = code == 0 ? Trim(so, 8000) : Trim(se + " " + so, 800);
      return r;
    }

    // "V100" / "1080 Ti" / "GPU-<uuid>" -> the card's number as nvidia-smi lists it now.
    // Plain numbers pass through; an unknown name is left as is so strata reports it.
    // "1080 Ti+V100" (a layer split: one card per name, joined by '+') or a single
    // "V100" / "1080 Ti" / "GPU-<uuid>" -> comma-separated numbers as nvidia-smi
    // lists them now ("0,1"). Plain numbers pass through; an unknown name is left
    // as is so strata reports it.
    private string ResolveGpu(string val)
    {
      if (string.IsNullOrEmpty(val)) return val;
      string want = val.Trim();
      int n;
      if (int.TryParse(want, out n)) return want;
      string so, se;
      if (RunCliNamed("nvidia-smi", "--query-gpu=index,name,uuid --format=csv,noheader", 8000, null, null, out so, out se) != 0)
        return want;
      string[] parts = want.Split('+');
      List<string> idxs = new List<string>();
      foreach (string part in parts) {
        string one = part.Trim();
        if (one.Length == 0) return want;
        int num;
        if (int.TryParse(one, out num)) { idxs.Add(one); continue; }
        string found = FindGpuIndex(one, so);
        if (found == null) return want;
        idxs.Add(found);
      }
      return string.Join(",", idxs.ToArray());
    }

    private static string FindGpuIndex(string want, string nvidiaCsv)
    {
      string norm = want.Replace(" ", "").Replace("-", "");
      foreach (string raw in nvidiaCsv.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) {
        string line = raw.Trim();
        string[] parts = line.Split(new char[] { ',' }, 3);
        if (parts.Length < 3) continue;
        string idx = parts[0].Trim(), name = parts[1].Trim(), uuid = parts[2].Trim();
        if (string.Equals(uuid, want, StringComparison.OrdinalIgnoreCase) ||
            name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.Replace(" ", "").Replace("-", "").IndexOf(norm, StringComparison.OrdinalIgnoreCase) >= 0)
          return idx;
      }
      return null;
    }

    // the manager owns port/access/key handling, so card flags for those are dropped
    public string BuildArgs(Spec spec, bool plan)
    {
      List<string> kept = new List<string>();
      List<string> src = spec.Launch;
      // Every card keeps its own --save-preset: Strata otherwise names the launch
      // profile after the base model and context alone, so the V100 and 1080 Ti twins
      // (and a fine-tune beside its base model) share launch/<model>-<ctx>.json and
      // cannot be told apart in `strata launch --status` (profile/config/log name).
      HashSet<string> valueFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "--port", "--access", "--save-preset", "--preset", "--output", "--plan", "--feed"
      };
      HashSet<string> dropFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "--yes", "--no-tui", "--restart", "--open"
      };
      for (int i = 0; i < src.Count; i++) {
        string t = src[i];
        if (t == "%*") continue;
        int eq = t.IndexOf('=');
        string flag = eq > 0 ? t.Substring(0, eq) : t;
        bool keepSavePreset = string.Equals(flag, "--save-preset", StringComparison.OrdinalIgnoreCase);
        if (valueFlags.Contains(flag) && !keepSavePreset) { if (eq < 0) i++; continue; }
        if (dropFlags.Contains(flag)) continue;
        if (string.Equals(flag, "--gpu", StringComparison.OrdinalIgnoreCase)) {
          // a card named by model ("V100", "1080 Ti") or UUID is resolved to
          // nvidia-smi's current number on every start: the preset does not
          // depend on PCI slot order or on which card is GPU 0
          if (eq > 0) { kept.Add("--gpu=" + ResolveGpu(t.Substring(eq + 1))); continue; }
          if (i + 1 < src.Count) { kept.Add(t); kept.Add(ResolveGpu(src[++i])); }
          else kept.Add(t);
          continue;
        }
        kept.Add(t);
      }
      StringBuilder sb = new StringBuilder("launch");
      foreach (string t in kept) sb.Append(' ').Append(LaunchSpec.Quote(t));
      // the port/access live in the launch profile's own fields, not in the engine argv:
      // --set port=8081 would append `--port 8081` to the engine's argv and the engine
      // rejects it ("unknown argument: --port" -> help + exit 1). The card's own
      // --port/--access are dropped above, so these trailing flags are what strata writes
      // into %LOCALAPPDATA%\Strata\launch\<name>.json and what serve binds.
      sb.Append(" --port ").Append(cfg.EnginePort);
      sb.Append(" --access ").Append(cfg.EngineAccess);
      if (plan) sb.Append(" --plan --output json");
      else sb.Append(" --yes --no-tui --restart --output json");
      return sb.ToString();
    }

    public OpResult Stop()
    {
      return Stop(null);
    }

    // caller can pass the profile from StatusTick: launch --status may report
    // nothing for a stuck engine, but runtime stop still knows the profile
    public OpResult Stop(string profile)
    {
      OpResult r = new OpResult();
      Stopwatch sw = Stopwatch.StartNew();
      string so, se;
      RunCli("launch --stop --yes --output json", 60000, out so, out se);
      ProbeResult p = Probe(cfg.EnginePort);
      if (p != null) {
        string prof = profile ?? "";
        if (prof.Length == 0) {
          string so2, se2;
          RunCli("launch --status --output json", 10000, out so2, out se2);
          Dictionary<string, object> d = Json.Parse(so2);
          List<object> running = Json.List(Json.Get(d, "running"));
          if (running.Count > 0) {
            Dictionary<string, object> first = Json.Dict(running[0]);
            prof = Json.Str(first, "profile", "");
          }
        }
        if (prof.Length > 0) {
          string so3, se3;
          RunCli("runtime stop --profile " + prof + " --output json", 60000, out so3, out se3);
        }
      }
      r.Seconds = (int)sw.Elapsed.TotalSeconds;
      p = Probe(cfg.EnginePort);
      r.Ok = p == null;
      r.Message = r.Ok ? "stopped" : "engine is still running after launch/runtime stop";
      return r;
    }

    public ProbeResult WaitReady(int timeoutMs)
    {
      return WaitReady(timeoutMs, -1);
    }

    private ProbeResult WaitReady(int timeoutMs, long generation)
    {
      int start = Environment.TickCount; // wrap-safe elapsed arithmetic
      while (unchecked(Environment.TickCount - start) < timeoutMs) {
        if (generation >= 0 && Aborted(generation)) return null;
        ProbeResult p = Probe(cfg.EnginePort);
        if (p != null && p.Loaded) return p;
        Thread.Sleep(600);
      }
      return null;
    }

    public List<string> Nvidia()
    {
      string so, se;
      RunCliNamed("nvidia-smi", "--query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu --format=csv,noheader", 8000, null, null, out so, out se);
      List<string> lines = new List<string>();
      foreach (string l in so.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)) lines.Add(l.Trim());
      return lines;
    }

    public int ClockLock()
    {
      string so, se;
      // an empty clock_args would run a bare `nvidia-smi` (exit 0, prints the GPU
      // table) and report a lock that never happened: without configured args go
      // straight to the elevated script, which knows what to lock
      if (!string.IsNullOrEmpty(cfg.ClockArgs) && cfg.ClockArgs.Trim().Length > 0) {
        int code = RunCliNamed("nvidia-smi", cfg.ClockArgs, 20000, null, null, out so, out se);
        if (code == 0) return 0;
      }
      try {
        ProcessStartInfo psi = new ProcessStartInfo(cfg.ClockScript);
        psi.UseShellExecute = true;
        psi.Verb = "runas";
        Process.Start(psi);
        return 1;
      } catch { return -1; }
    }

    private int RunCliNamed(string exe, string args, int timeoutMs, string envName, string envValue, out string stdout, out string stderr)
    {
      stdout = "";
      stderr = "";
      try {
        ProcessStartInfo psi = new ProcessStartInfo(exe, args);
        psi.WorkingDirectory = cfg.WorkDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        if (envName != null) psi.EnvironmentVariables[envName] = envValue;
        Process p = Process.Start(psi);
        // async pipe reads: synchronous ReadToEnd on both streams deadlocks when
        // the unread one fills its buffer, and the timeout would not help because
        // WaitForExit ran only after both reads finished
        StringBuilder so = new StringBuilder();
        StringBuilder se = new StringBuilder();
        p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
        p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (se) se.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs)) { KillTree(p); return -1; }
        // parameterless WaitForExit flushes the async output handlers
        p.WaitForExit();
        lock (so) stdout = so.ToString();
        lock (se) stderr = se.ToString();
        return p.HasExited ? p.ExitCode : -1;
      } catch (Exception e) {
        stderr = e.Message;
        return -1;
      }
    }

    // `strata launch` for a model load: unlike the short CLI probes it is tracked so
    // StopEngine can kill it immediately and WaitReady is not held for a killed start.
    private int RunCliTracked(string args, int timeoutMs, long generation, out string stdout, out string stderr)
    {
      string key = ApiKey;
      stdout = "";
      stderr = "";
      try {
        if (Aborted(generation)) { stderr = "cancelled"; return -1; }
        ProcessStartInfo psi = new ProcessStartInfo(cfg.StrataCmd, args);
        psi.WorkingDirectory = cfg.WorkDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        if (key != null) psi.EnvironmentVariables["STRATA_SERVER_KEY"] = key;
        Process p = Process.Start(psi);
        bool tracked = false;
        lock (procGate) {
          if (generation == startGeneration) { launchProcess = p; tracked = true; }
        }
        if (!tracked) { KillTree(p); stderr = "cancelled"; return -1; }
        try {
          StringBuilder so = new StringBuilder();
          StringBuilder se = new StringBuilder();
          p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (so) so.AppendLine(e.Data); };
          p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) lock (se) se.AppendLine(e.Data); };
          p.BeginOutputReadLine();
          p.BeginErrorReadLine();
          if (!p.WaitForExit(timeoutMs)) { KillTree(p); return -1; }
          p.WaitForExit();
          lock (so) stdout = so.ToString();
          lock (se) stderr = se.ToString();
          if (Aborted(generation)) return -1;
          return p.HasExited ? p.ExitCode : -1;
        } finally {
          lock (procGate) { if (object.ReferenceEquals(launchProcess, p)) launchProcess = null; }
        }
      } catch (Exception e) {
        stderr = e.Message;
        return -1;
      }
    }

    // kills the whole process tree: strata.cmd spawns the engine as a child and
    // Process.Kill alone would leave the orphan holding the engine port
    private static void KillTree(Process p)
    {
      try {
        ProcessStartInfo k = new ProcessStartInfo("taskkill", "/PID " + p.Id + " /T /F");
        k.UseShellExecute = false;
        k.CreateNoWindow = true;
        Process killer = Process.Start(k);
        if (killer != null) { killer.WaitForExit(10000); killer.Close(); }
        return;
      } catch { }
      try { p.Kill(); } catch { }
    }

    private static string Trim(string s, int max)
    {
      s = s.Replace("\r", " ").Replace("\n", " ").Trim();
      return s.Length > max ? s.Substring(0, max) : s;
    }
  }
}

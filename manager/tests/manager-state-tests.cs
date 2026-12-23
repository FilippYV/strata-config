// State-machine regression tests for the Strata manager.
//
// Compiled together with the production sources (no WinForms entry point):
//   csc /target:exe /out:tests\manager-state-tests.exe ... tests\manager-state-tests.cs
//
// The tests cover the bug behind "Свап не идёт · switch did not finish": the
// status poll used to clear a queued/loading request when `launch --status`
// lagged behind the worker, and the API/UI had no way to tell a load from an
// unload. Reflection is used only for the private state fields, so production
// code keeps its narrow surface.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using StrataManager;

internal static class ManagerStateTests
{
  private static int passed;
  private static int failed;
  private static readonly List<string> tempDirs = new List<string>();

  private static int Main()
  {
    Run("queued request survives an engine-gone status tick", QueuedRequestSurvives);
    Run("loading transition survives an engine-gone status tick", LoadingSurvives);
    Run("loaded engine crash clears the loaded model", LoadedCrashClears);
    Run("crash keeps a queued switch to another model", CrashKeepsQueuedSwitch);
    Run("unloading transition survives an engine-gone status tick", UnloadingSurvives);
    Run("state JSON reports loading/unloading with seconds", StateJsonReportsPhase);
    Run("WaitForModel queue timeout cleans its job", WaitQueueTimeout);
    Run("waiting request survives a newer request and load timeout", WaitSurvivesLaterRequest);
    Run("ready job reserves forwarding for its waiters atomically", WaitReadyReserves);
    Run("RequestModel installs jobs in FIFO order and joins the tail", RequestModelQueuesSynchronously);
    Run("RequestCustom queues in FIFO order and does not bypass the queue", RequestCustomYields);
    Run("forward timeout config parses and saves", ForwardTimeoutConfig);
    Run("launch JSON becomes a human-readable error", ParseLaunchResultTest);
    Run("catalog uses one snapshot for every model", CatalogOneSnapshot);
    Run("status tick keeps pids while the engine is alive", StatusTickKeepsPids);
    Run("stop reports a still-running engine instead of raw JSON", StopStillRunning);
    Run("LogLine survives concurrent writers", LogLineStress);
    Run("dashboard assets bypass remote auth, data paths do not", DashboardAssetsExempt);
    Run("harness JSON carries the live groups, models and key slot", HarnessJsonCarriesConfig);
    Run("every card keeps its save-preset name (own builds and official twins)", OwnBuildKeepsPresetName);
    Run("canonical + context picks the right 256K/512K variant", CanonicalContextMatch);
    Run("512K request is not served by a loaded 256K engine", LoadedContextIdentity);
    Run("probe treats a running unloaded engine as present", ProbeUnloadedEngine);

    Console.WriteLine();
    Console.WriteLine(passed + " passed, " + failed + " failed");
    foreach (string dir in tempDirs) { try { Directory.Delete(dir, true); } catch { } }
    return failed == 0 ? 0 : 1;
  }

  private static void Run(string name, Action test)
  {
    try {
      test();
      passed++;
      Console.WriteLine("ok   " + name);
    } catch (Exception e) {
      failed++;
      Console.WriteLine("FAIL " + name);
      Console.WriteLine("     " + e);
    }
  }

  private static void Assert(bool ok, string message)
  {
    if (!ok) throw new Exception(message);
  }

  // Some machines block executables outside the manager folder from writing to
  // %TEMP% (AppLocker/Defender policy): fall back to a folder next to the test.
  private static string NewTempDir()
  {
    Exception last = null;
    string[] roots = new string[] {
      Path.GetTempPath(),
      Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tmp")
    };
    foreach (string root in roots) {
      try {
        string dir = Path.Combine(root, "strata-manager-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
      } catch (Exception e) { last = e; }
    }
    throw new Exception("cannot create a test directory", last);
  }

  private static Manager NewManager()
  {
    string dir = NewTempDir();
    Config c = new Config();
    c.ManagerDir = dir;
    c.SourcePath = Path.Combine(dir, "router.json");
    c.GroupsFile = Path.Combine(dir, "groups.json");
    c.LogFile = Path.Combine(dir, "swaps.log");
    c.WorkDir = dir;
    c.StrataCmd = Path.Combine(dir, "no-such-strata.cmd"); // never spawn the real CLI
    c.IdleEnabled = false;
    c.SwapTimeoutSeconds = 2; // keep the waiter threads in tests short
    c.Models.Add(Spec("qwen4-ud-q8-512k", "qwen4-35b-a3b-ud-q8_k_xl"));
    c.Models.Add(Spec("1080ti-gyro-s-k8v4-256k", "qwen3.8-flash-next-gyro-gyro-s"));
    return new Manager(c);
  }

  private static Spec Spec(string preset, string canonical)
  {
    Spec s = new Spec();
    s.Id = preset;
    s.Preset = preset;
    s.Canonical = canonical;
    s.Name = preset;
    s.Context = 524288;
    return s;
  }

  private static FieldInfo Field(string name)
  {
    FieldInfo f = typeof(Manager).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
    if (f == null) throw new Exception("missing field " + name);
    return f;
  }

  private static object Get(Manager m, string name) { return Field(name).GetValue(m); }
  private static void Set(Manager m, string name, object value) { Field(name).SetValue(m, value); }

  private static System.Collections.IList Jobs(Manager m)
  {
    return (System.Collections.IList)Get(m, "queue");
  }

  private static Type JobType()
  {
    Type t = typeof(Manager).GetNestedType("Job", BindingFlags.Public | BindingFlags.NonPublic);
    if (t == null) throw new Exception("missing nested Job type");
    return t;
  }

  private static object NewJob(string preset, string state)
  {
    Type t = JobType();
    object job = Activator.CreateInstance(t);
    t.GetField("Preset").SetValue(job, preset);
    t.GetField("State").SetValue(job, state);
    return job;
  }

  private static object JobGet(object job, string name)
  {
    FieldInfo f = JobType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    if (f == null) throw new Exception("missing Job field " + name);
    return f.GetValue(job);
  }

  private static void JobSet(object job, string name, object value)
  {
    FieldInfo f = JobType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    if (f == null) throw new Exception("missing Job field " + name);
    f.SetValue(job, value);
  }

  private static void BeginPhase(Manager m, string kind, string preset)
  {
    MethodInfo mi = typeof(Manager).GetMethod("BeginPhaseLocked", BindingFlags.NonPublic | BindingFlags.Instance);
    if (mi == null) throw new Exception("missing BeginPhaseLocked");
    mi.Invoke(m, new object[] { kind, preset });
  }

  private static object Call(Manager m, string name, params object[] args)
  {
    MethodInfo mi = typeof(Manager).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance);
    if (mi == null) throw new Exception("missing method " + name);
    return mi.Invoke(m, args);
  }

  private static string WaitStatusOf(object result)
  {
    return Convert.ToString(JobLikeField(result, "Status"));
  }

  private static object JobLikeField(object obj, string name)
  {
    FieldInfo f = obj.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    if (f == null) throw new Exception("missing field " + name + " on " + obj.GetType().Name);
    return f.GetValue(obj);
  }

  // regression: at startup `launch --status` still says "nothing running" while the
  // request is queued. That cleared `wanted` and the request logged
  // "switch did not finish for ..." after ~8 s, without the worker starting anything.
  private static void QueuedRequestSurvives()
  {
    Manager m = NewManager();
    Jobs(m).Add(NewJob("qwen4-ud-q8-512k", "queued"));
    Set(m, "loadedDone", null);
    Set(m, "activeJob", null);

    m.NoteEngineGone();

    Assert(Jobs(m).Count == 1 && (string)JobGet(Jobs(m)[0], "Preset") == "qwen4-ud-q8-512k",
      "queued request was dropped by the status tick");
    Assert(m.Phase == "", "idle status tick must not invent a transition");
  }

  private static void LoadingSurvives()
  {
    Manager m = NewManager();
    object job = NewJob("qwen4-ud-q8-512k", "loading");
    Jobs(m).Add(job);
    Set(m, "activeJob", job);
    Set(m, "active", "qwen4-ud-q8-512k");
    BeginPhase(m, "loading", "qwen4-ud-q8-512k");

    m.NoteEngineGone();

    Assert(Jobs(m).Count == 1, "loading request was dropped by the status tick");
    Assert(ReferenceEquals(Get(m, "activeJob"), job), "worker transition was dropped by the status tick");
    Assert(Convert.ToString(Get(m, "active")) == "qwen4-ud-q8-512k", "active preset was cleared");
    Assert(m.Phase == "loading", "loading phase was cleared by the status tick");
  }

  private static void LoadedCrashClears()
  {
    Manager m = NewManager();
    Set(m, "loadedDone", "qwen4-ud-q8-512k");

    m.NoteEngineGone();

    Assert(Get(m, "loadedDone") == null, "crashed model is still reported loaded");
    Assert(Jobs(m).Count == 0, "crash must not invent a request");
  }

  private static void CrashKeepsQueuedSwitch()
  {
    Manager m = NewManager();
    Jobs(m).Add(NewJob("1080ti-gyro-s-k8v4-256k", "queued"));
    Set(m, "loadedDone", "qwen4-ud-q8-512k");

    m.NoteEngineGone();

    Assert(Get(m, "loadedDone") == null, "crashed model is still reported loaded");
    Assert(Jobs(m).Count == 1 && (string)JobGet(Jobs(m)[0], "Preset") == "1080ti-gyro-s-k8v4-256k",
      "a queued switch to another model must stay queued");
  }

  private static void UnloadingSurvives()
  {
    Manager m = NewManager();
    Set(m, "loadedDone", "qwen4-ud-q8-512k");
    Set(m, "stopPending", true);
    BeginPhase(m, "unloading", "qwen4-ud-q8-512k");

    m.NoteEngineGone();

    Assert(m.Phase == "unloading", "unloading phase was cleared by the status tick");
    Assert(Convert.ToString(Get(m, "loadedDone")) == "qwen4-ud-q8-512k",
      "the stop path must own the final state clear");
  }

  private static void StateJsonReportsPhase()
  {
    Manager m = NewManager();
    BeginPhase(m, "loading", "qwen4-ud-q8-512k");
    string json = Convert.ToString(Call(m, "StateJson"));
    Dictionary<string, object> d = Json.Parse(json);
    Assert(d != null, "StateJson is not valid JSON");
    Assert(Json.Str(d, "phase", "") == "loading", "phase is not reported");
    Assert(Json.Str(d, "phase_preset", "") == "qwen4-ud-q8-512k", "phase_preset is not reported");
    Assert(Json.Bool(d, "swap_running", false), "swap_running must be true while loading");
    Assert(Json.Bool(d, "stop_pending", true) == false, "stop_pending must be false");
    Assert(Json.Str(d, "active", "") == "qwen4-ud-q8-512k", "active must name the loading preset");
    Assert(Json.Int(d, "phase_seconds", -1) >= 0, "phase_seconds is missing");

    BeginPhase(m, "unloading", "qwen4-ud-q8-512k");
    Set(m, "stopPending", true);
    d = Json.Parse(Convert.ToString(Call(m, "StateJson")));
    Assert(Json.Str(d, "phase", "") == "unloading", "unloading phase is not reported");
    Assert(Json.Bool(d, "swap_running", false), "swap_running must be true while unloading");
    Assert(Json.Bool(d, "stop_pending", false), "stop_pending is not reported");
    Assert(Json.Str(d, "active", "x") == "", "active is a loading-only field");
  }

  // Strata 0.1.78 names a saved launch after the base model and context unless
  // --save-preset names it; an official build and its fine-tune at the same
  // context would otherwise share launch/<model>-<ctx>.json and refuse each other.
  // Own builds (--custom-label) therefore keep --save-preset; official cards drop it.
  private static void OwnBuildKeepsPresetName()
  {
    Manager m = NewManager();
    Spec own = Spec("qwen4-fable5-q8-256k", "qwen4-35b-a3b-custom-fable-5-q8-0");
    own.Launch = new List<string> {
      "--save-preset", "qwen4-fable5-q8-256k", "--family", "qwen4-35b-a3b", "--model", "UD-Q8_K_XL",
      "--model-path", @"C:\strata\models\qwen4-35b-a3b-fable5-q8_0\Qwen4-35B-A3B-Fable-5-Coding-Distilled-GGUF-Q8_0.gguf",
      "--custom-label", "Fable-5 Q8_0", "--data-dir", @"C:\strata-models", "--context", "256k",
      "--vision", "cpu", "--drafting", "mtp", "--gpu", "0",
      "--set", "vram-reserve-mib=512", "--set", "kv-resident=16384",
      "--access", "lan", "--port", "8080", "--api-key-env", "STRATA_SERVER_KEY", "--restart", "--yes", "--no-tui"
    };
    string a = m.Eng.BuildArgs(own, false);
    Assert(a.Contains("--save-preset qwen4-fable5-q8-256k"), "own build must keep its save-preset name: " + a);
    Assert(a.Contains("--custom-label") && a.Contains("Fable-5 Q8_0"), "custom label must be passed: " + a);
    Assert(a.Contains("--model-path"), "model path must be passed: " + a);
    // BuildArgs appends its own --yes --no-tui --restart; the card's copies must be
    // dropped, so each appears exactly once in the final command line.
    Assert(a.Split(new string[] { "--restart" }, StringSplitOptions.None).Length == 2
      && a.Split(new string[] { " --yes " }, StringSplitOptions.None).Length == 2
      && a.Split(new string[] { "--no-tui" }, StringSplitOptions.None).Length == 2,
      "card yes/no-tui/restart flags must be dropped, manager tail kept once: " + a);
    Assert(!a.Contains("--save-preset qwen4-ud-q8-512k"), "the default preset name must not leak in: " + a);
    Assert(a.Contains(" --port " + m.Cfg.EnginePort), "engine port must be the manager's: " + a);
    Assert(a.Contains(" --access " + m.Cfg.EngineAccess), "engine access must be the manager's: " + a);

    Spec official = Spec("qwen4-ud-q8-512k", "qwen4-35b-a3b-ud-q8_k_xl");
    official.Launch = new List<string> { "--save-preset", "qwen4-ud-q8-512k", "--family", "qwen4-35b-a3b", "--model", "UD-Q8_K_XL", "--access", "lan", "--port", "8080" };
    string b = m.Eng.BuildArgs(official, false);
    // official cards keep --save-preset too: V100 and 1080 Ti twins share the same
    // model + context, so without it they would share one launch profile
    Assert(b.Contains("--save-preset qwen4-ud-q8-512k"), "official card must keep its save-preset name: " + b);
    Assert(b.Split(new string[] { "--save-preset" }, StringSplitOptions.None).Length == 2, "save-preset must appear once: " + b);
    Assert(b.Contains("--family qwen4-35b-a3b"), "family must stay: " + b);
  }

  // regression: a remote browser loads /dash and /dashboard-view.js without the key
  // (script tags cannot send Authorization), then enters the key for the API calls.
  // The view-model script must be treated as a static dashboard asset, not as data.
  private static void DashboardAssetsExempt()
  {
    Assert(Manager.IsDashboardAsset("/dash"), "/dash must be public");
    Assert(Manager.IsDashboardAsset("/dash/"), "/dash/ must be public");
    Assert(Manager.IsDashboardAsset("/dashboard-view.js"), "/dashboard-view.js must be public");
    Assert(Manager.IsDashboardAsset("/harness"), "/harness must be public");
    Assert(Manager.IsDashboardAsset("/harness/"), "/harness/ must be public");
    Assert(Manager.IsDashboardAsset("/harness-view.js"), "/harness-view.js must be public");
    Assert(!Manager.IsDashboardAsset("/manager/state"), "state must stay behind auth");
    Assert(!Manager.IsDashboardAsset("/manager/harness"), "harness data must stay behind auth");
    Assert(!Manager.IsDashboardAsset("/v1/models"), "the catalog must stay behind auth");
    Assert(!Manager.IsDashboardAsset("/metrics"), "metrics must stay behind auth");
  }

  // the /harness page is built from /manager/harness: it must carry the live
  // groups, each model's name/context/image flags and a key slot, and only the
  // models listed in a group are offered for that group.
  private static void HarnessJsonCarriesConfig()
  {
    string dir = NewTempDir();
    Config c = new Config();
    c.ManagerDir = dir;
    c.SourcePath = Path.Combine(dir, "router.json");
    c.GroupsFile = Path.Combine(dir, "groups.json");
    c.LogFile = Path.Combine(dir, "swaps.log");
    c.WorkDir = dir;
    c.StrataCmd = Path.Combine(dir, "no-such-strata.cmd");
    Spec a = Spec("qwen4-ud-q8-256k", "qwen4-35b-a3b-ud-q8_k_xl");
    a.Name = "Qwen4 256k";
    a.Context = 262144;
    a.Image = true;
    Spec b = Spec("gyro-m-256k", "qwen3.8-flash-next-gyro-gyro-m");
    b.Name = "Gyro-M 256k";
    b.Context = 262144;
    b.Image = false;
    c.Models.Add(a);
    c.Models.Add(b);
    File.WriteAllText(c.GroupsFile,
      "{\"groups\":[{\"name\":\"1080 Ti\",\"default\":\"qwen4-ud-q8-256k\",\"items\":[\"qwen4-ud-q8-256k\",\"gyro-m-256k\"]}]}");
    Manager m = new Manager(c);

    MethodInfo mi = typeof(Manager).GetMethod("HarnessJson", BindingFlags.NonPublic | BindingFlags.Instance);
    if (mi == null) throw new Exception("missing HarnessJson");
    Dictionary<string, object> d = Json.Parse((string)mi.Invoke(m, null));
    Assert(Json.Bool(d, "ok", false), "ok must be true");
    Assert(Json.Int(d, "public_port", 0) == 8080, "public_port is missing");
    Assert(Json.Str(d, "base_url", "") == "http://localhost:8080/v1", "base_url is wrong: " + Json.Str(d, "base_url", ""));
    Assert(Json.Get(d, "api_key") is string, "api_key slot must be present (even when empty)");

    List<object> groups = Json.List(Json.Get(d, "groups"));
    Assert(groups != null && groups.Count == 1, "one group expected");
    Dictionary<string, object> g = Json.Dict(groups[0]);
    Assert(Json.Str(g, "name", "") == "1080 Ti", "group name is wrong");
    Assert(Json.Str(g, "default", "") == "qwen4-ud-q8-256k", "group default is wrong");
    List<object> items = Json.List(Json.Get(g, "items"));
    Assert(items != null && items.Count == 2 && Convert.ToString(items[0]) == "qwen4-ud-q8-256k"
      && Convert.ToString(items[1]) == "gyro-m-256k", "group items are wrong");

    List<object> models = Json.List(Json.Get(d, "models"));
    Assert(models != null && models.Count == 2, "two models expected");
    Dictionary<string, object> m0 = Json.Dict(models[0]);
    Assert(Json.Str(m0, "id", "") == "qwen4-ud-q8-256k", "model id is wrong");
    Assert(Json.Str(m0, "name", "") == "Qwen4 256k", "model name is wrong");
    Assert(Json.Str(m0, "canonical", "") == "qwen4-35b-a3b-ud-q8_k_xl", "canonical is wrong");
    Assert(Json.Int(m0, "context", 0) == 262144, "context is wrong");
    Assert(Json.Bool(m0, "image", false), "image flag is wrong");
    Dictionary<string, object> m1 = Json.Dict(models[1]);
    Assert(Json.Bool(m1, "image", true) == false, "text-only image flag is wrong");
  }

  // the 256K/512K/1M cards share one canonical id: the context from /v1/models
  // must pick the matching preset, otherwise the dashboard reports 256K for a 512K engine
  private static void CanonicalContextMatch()
  {
    string dir = NewTempDir();
    Config c = new Config();
    c.ManagerDir = dir;
    c.SourcePath = Path.Combine(dir, "router.json");
    c.GroupsFile = Path.Combine(dir, "groups.json");
    c.LogFile = Path.Combine(dir, "swaps.log");
    c.WorkDir = dir;
    Spec a = Spec("qwen4-ud-q8-256k", "qwen4-35b-a3b-ud-q8_k_xl");
    a.Context = 262144;
    Spec b = Spec("qwen4-ud-q8-512k", "qwen4-35b-a3b-ud-q8_k_xl");
    b.Context = 524288;
    c.Models.Add(a);
    c.Models.Add(b);
    Manager m = new Manager(c);

    MethodInfo mi = typeof(Manager).GetMethod("CanonicalToPreset", BindingFlags.NonPublic | BindingFlags.Instance);
    if (mi == null) throw new Exception("missing CanonicalToPreset");
    string at256 = (string)mi.Invoke(m, new object[] { "qwen4-35b-a3b-ud-q8_k_xl", 262144 });
    string at512 = (string)mi.Invoke(m, new object[] { "qwen4-35b-a3b-ud-q8_k_xl", 524288 });
    string unknown = (string)mi.Invoke(m, new object[] { "qwen4-35b-a3b-ud-q8_k_xl", 0 });
    Assert(at256 == "qwen4-ud-q8-256k", "256K context mapped to " + at256);
    Assert(at512 == "qwen4-ud-q8-512k", "512K context mapped to " + at512);
    Assert(unknown == "qwen4-ud-q8-256k", "unknown context must fall back to the first variant");
  }

  // regression: the router used to accept any engine with the same canonical id.
  // A 512K request was then forwarded to the loaded 256K engine and never swapped.
  private static void LoadedContextIdentity()
  {
    Spec a = Spec("qwen4-ud-q8-256k", "qwen4-35b-a3b-ud-q8_k_xl");
    a.Context = 262144;
    Spec b = Spec("qwen4-ud-q8-512k", "qwen4-35b-a3b-ud-q8_k_xl");
    b.Context = 524288;
    ProbeResult p = new ProbeResult();
    p.Id = "qwen4-35b-a3b-ud-q8_k_xl";
    p.Loaded = true;
    p.Context = 262144;
    Assert(Manager.Serves(p, a), "a 256K engine must serve a 256K request");
    Assert(!Manager.Serves(p, b), "a 256K engine must not serve a 512K request");
    p.Context = 524288;
    Assert(Manager.Serves(p, b), "a 512K engine must serve a 512K request");
    p.Context = 0;
    Assert(Manager.Serves(p, b), "an unknown engine context must not force a reload");
    p.Loaded = false;
    Assert(!Manager.Serves(p, b), "an unloaded engine must never serve a request");
  }

  private static TcpListener StartLoadedEngine(int requests, out int port)
  {
    TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Thread server = new Thread(delegate() {
      try {
        for (int i = 0; i < requests; i++) {
          using (TcpClient client = listener.AcceptTcpClient())
          using (NetworkStream ns = client.GetStream()) {
            byte[] buf = new byte[4096];
            int total = 0;
            while (total < buf.Length) {
              int n = ns.Read(buf, total, buf.Length - total);
              if (n <= 0) break;
              total += n;
              if (Encoding.ASCII.GetString(buf, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0) break;
            }
            string req = Encoding.ASCII.GetString(buf, 0, total);
            string body = req.StartsWith("GET /v1/models", StringComparison.Ordinal)
              ? "{\"object\":\"list\",\"data\":[{\"id\":\"fake-model\",\"meta\":{\"n_ctx\":1024},\"status\":{\"value\":\"loaded\"},\"architecture\":{\"input_modalities\":[\"text\"]}}]}"
              : "{\"status\":\"ok\",\"loaded\":true,\"model\":\"fake-model\",\"max_context\":1024,\"images\":false}";
            byte[] b = Encoding.UTF8.GetBytes(body);
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
              "Content-Length: " + b.Length + "\r\nConnection: close\r\n\r\n");
            ns.Write(h, 0, h.Length);
            ns.Write(b, 0, b.Length);
            ns.Flush();
          }
        }
      } catch { }
    });
    server.IsBackground = true;
    server.Start();
    return listener;
  }

  private static void CatalogOneSnapshot()
  {
    Manager m = NewManager();
    Spec q = m.Find("qwen4-ud-q8-512k");
    Set(m, "loadedDone", q.Preset);
    Set(m, "loadedCanonical", q.Canonical);
    Set(m, "loadedCtx", q.Context);
    Set(m, "loadedImage", q.Image);
    Set(m, "customLoaded", false);
    string json = (string)Call(m, "CatalogJson");
    Dictionary<string, object> d = Json.Parse(json);
    int loadedCount = 0;
    string loadedId = "";
    foreach (object o in Json.List(Json.Get(d, "data"))) {
      Dictionary<string, object> item = Json.Dict(o);
      Dictionary<string, object> st = Json.Dict(Json.Get(item, "status"));
      if (st != null && Json.Str(st, "value", "") == "loaded") {
        loadedCount++;
        loadedId = Json.Str(item, "id", "");
      }
    }
    Assert(loadedCount == 1, "expected one loaded model, got " + loadedCount);
    Assert(loadedId == "qwen4-ud-q8-512k", "wrong loaded model: " + loadedId);
  }

  private static void StatusTickKeepsPids()
  {
    Manager m = NewManager();
    int port;
    TcpListener listener = StartLoadedEngine(1, out port);
    try {
      m.Cfg.PublicPort = port;
      Set(m, "profileSlug", "launch-fake");
      Set(m, "hostPid", 123L);
      Set(m, "childPid", 456L);
      m.StatusTick();
      Assert(Convert.ToInt64(Get(m, "hostPid")) == 123, "host pid was zeroed while the engine is alive");
      Assert(Convert.ToInt64(Get(m, "childPid")) == 456, "child pid was zeroed while the engine is alive");
      Assert(Convert.ToString(Get(m, "profileSlug")) == "launch-fake", "profile slug was cleared");
    } finally {
      try { listener.Stop(); } catch { }
    }
  }

  private static void StopStillRunning()
  {
    int port;
    TcpListener listener = StartLoadedEngine(2, out port);
    try {
      string dir = NewTempDir();
      Config c = new Config();
      c.EnginePort = port;
      c.ApiKeyFile = Path.Combine(dir, "missing-key");
      c.StrataCmd = Path.Combine(dir, "no-such-strata.cmd");
      c.WorkDir = dir;
      Engine e = new Engine(c);
      OpResult r = e.Stop("launch-fake");
      Assert(!r.Ok, "a still-running engine must not report a successful stop");
      Assert(r.Message.IndexOf("still running", StringComparison.OrdinalIgnoreCase) >= 0,
        "stop failure message is not clear: " + r.Message);
    } finally {
      try { listener.Stop(); } catch { }
    }
  }

  private static void LogLineStress()
  {
    Manager m = NewManager();
    Thread[] threads = new Thread[10];
    for (int i = 0; i < threads.Length; i++) {
      int id = i;
      threads[i] = new Thread(delegate() {
        for (int j = 0; j < 100; j++) m.LogLine("stress " + id + " " + j);
      });
      threads[i].Start();
    }
    foreach (Thread t in threads) t.Join(5000);
    Assert(File.Exists(m.Cfg.LogFile), "log file was not created");
    int lines = File.ReadAllLines(m.Cfg.LogFile).Length;
    Assert(lines >= 1000, "concurrent LogLine lost lines: " + lines);
  }

  private static void ParseLaunchResultTest()
  {
    bool ok, reused;
    string error;
    Engine.ParseLaunchResult(0,
      "{\"schema_version\":1,\"ok\":true,\"reused\":true,\"urls\":[\"http://127.0.0.1:8081\"]}",
      "", out ok, out reused, out error);
    Assert(ok, "ok:true must parse as success");
    Assert(reused, "reused:true must be reported");
    Assert(error.Length == 0, "success must not produce an error");

    Engine.ParseLaunchResult(0,
      "{\"ok\":false,\"error\":{\"code\":2,\"message\":\"helper stopped\"}}",
      "", out ok, out reused, out error);
    Assert(!ok, "ok:false must parse as failure");
    Assert(error == "code 2: helper stopped", "unexpected error text: " + error);
    Assert(!error.Contains("schema_version"), "raw JSON leaked into the error");

    Engine.ParseLaunchResult(1, "", "boom", out ok, out reused, out error);
    Assert(!ok, "non-zero exit must parse as failure");
    Assert(error.Contains("boom"), "stderr text was not used: " + error);
  }

  private static void ForwardTimeoutConfig()
  {
    string dir = NewTempDir();
    Config c = new Config();
    c.SourcePath = Path.Combine(dir, "router.json");
    c.GroupsFile = Path.Combine(dir, "groups.json");
    c.LogFile = Path.Combine(dir, "swaps.log");
    c.WorkDir = dir;
    c.ForwardTimeoutSeconds = 1200;
    c.StartReadyTimeoutSeconds = 180;
    c.Models.Add(Spec("m", "canonical"));
    Loader.SaveConfig(c);
    Config loaded = Loader.LoadConfig(c.SourcePath);
    Assert(loaded.ForwardTimeoutSeconds == 1200,
      "saved forward_timeout_s did not round-trip: " + loaded.ForwardTimeoutSeconds);
    Assert(loaded.StartReadyTimeoutSeconds == 180,
      "saved start_ready_timeout_s did not round-trip: " + loaded.StartReadyTimeoutSeconds);

    File.WriteAllText(Path.Combine(dir, "old.json"),
      "{\"models\":[{\"id\":\"m\",\"preset\":\"m\",\"canonical\":\"c\"}]}");
    Config old = Loader.LoadConfig(Path.Combine(dir, "old.json"));
    Assert(old.ForwardTimeoutSeconds == 900,
      "missing forward_timeout_s must default to 900, got " + old.ForwardTimeoutSeconds);
    Assert(old.StartReadyTimeoutSeconds == 120,
      "missing start_ready_timeout_s must default to 120, got " + old.StartReadyTimeoutSeconds);
  }

  // /v1/models can be empty while /health says loaded:false. Probe must return a
  // non-null result, otherwise the worker thinks there is no engine and lets
  // launch --restart reuse a stuck process forever.
  private static void ProbeUnloadedEngine()
  {
    TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Thread server = new Thread(delegate() {
      try {
        for (int i = 0; i < 2; i++) {
          using (TcpClient client = listener.AcceptTcpClient())
          using (NetworkStream ns = client.GetStream()) {
            byte[] buf = new byte[4096];
            int total = 0;
            while (total < buf.Length) {
              int n = ns.Read(buf, total, buf.Length - total);
              if (n <= 0) break;
              total += n;
              if (Encoding.ASCII.GetString(buf, 0, total).IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0) break;
            }
            string req = Encoding.ASCII.GetString(buf, 0, total);
            string body = req.StartsWith("GET /v1/models", StringComparison.Ordinal)
              ? "{\"object\":\"list\",\"data\":[]}"
              : "{\"status\":\"ok\",\"loaded\":false,\"model\":\"fake-model\",\"max_context\":1024,\"images\":true}";
            byte[] b = Encoding.UTF8.GetBytes(body);
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
              "Content-Length: " + b.Length + "\r\nConnection: close\r\n\r\n");
            ns.Write(h, 0, h.Length);
            ns.Write(b, 0, b.Length);
            ns.Flush();
          }
        }
      } catch { }
    });
    server.IsBackground = true;
    server.Start();
    try {
      Config c = new Config();
      c.ApiKeyFile = Path.Combine(NewTempDir(), "missing-key");
      Engine e = new Engine(c);
      ProbeResult p = e.Probe(port);
      Assert(p != null, "probe returned null for a running unloaded engine");
      Assert(!p.Loaded, "an unloaded engine must not report loaded");
      Assert(p.Id == "fake-model", "health model was not used");
      Assert(p.Context == 1024, "health context was not used");
      Assert(p.Image, "health image flag was not used");
    } finally {
      try { listener.Stop(); } catch { }
      server.Join(2000);
    }
  }

  private static void WaitQueueTimeout()
  {
    Manager m = NewManager();
    Spec q = m.Find("qwen4-ud-q8-512k");
    object r = Call(m, "WaitForModel", q, 80, 5000);
    Assert(WaitStatusOf(r) == "QueueTimeout", "expected QueueTimeout, got " + WaitStatusOf(r));
    Assert(Jobs(m).Count == 0, "a queue timeout with no waiters left must drop the queued job");
  }

  private static void WaitSurvivesLaterRequest()
  {
    Manager m = NewManager();
    Spec q = m.Find("qwen4-ud-q8-512k");
    object gate = Get(m, "gate");
    object result = null;
    Thread waiter = new Thread(delegate() {
      try { result = Call(m, "WaitForModel", q, 5000, 250); } catch { result = null; }
    });
    waiter.IsBackground = true;
    waiter.Start();
    Thread.Sleep(150);
    Assert(Jobs(m).Count == 1, "first request did not enqueue a job");
    m.RequestModel("1080ti-gyro-s-k8v4-256k");
    Assert(Jobs(m).Count == 2, "a request for another model must queue, not replace the first one");
    lock (gate) {
      object job = Jobs(m)[0];
      JobSet(job, "State", "loading");
      JobSet(job, "LoadStartedAt", (DateTime?)DateTime.UtcNow);
      Monitor.PulseAll(gate);
    }
    waiter.Join(3000);
    Assert(!waiter.IsAlive, "waiter stuck");
    Assert(result != null && WaitStatusOf(result) == "LoadTimeout",
      "the later request must not cancel the first waiter; expected LoadTimeout, got " +
      (result == null ? "null" : WaitStatusOf(result)));
    Assert(Jobs(m).Count == 2 && (string)JobGet(Jobs(m)[0], "Preset") == "qwen4-ud-q8-512k",
      "FIFO order changed after a later request");
    m.CancelRequest();
  }

  private static void WaitReadyReserves()
  {
    Manager m = NewManager();
    Spec q = m.Find("qwen4-ud-q8-512k");
    object gate = Get(m, "gate");
    object result = null;
    Thread waiter = new Thread(delegate() {
      try { result = Call(m, "WaitForModel", q, 5000, 5000); } catch { result = null; }
    });
    waiter.IsBackground = true;
    waiter.Start();
    Thread.Sleep(150);
    Assert(Jobs(m).Count == 1, "job was not enqueued");
    lock (gate) {
      object job = Jobs(m)[0];
      Jobs(m).Remove(job);
      Call(m, "FinishActiveJobLocked", job, true, "");
    }
    waiter.Join(3000);
    Assert(result != null && WaitStatusOf(result) == "Ready",
      "expected Ready, got " + (result == null ? "null" : WaitStatusOf(result)));
    Assert(Convert.ToInt32(Get(m, "forwarding")) == 1,
      "a ready job must reserve forwarding for its waiter atomically");
    m.EndForward();
    Assert(Convert.ToInt32(Get(m, "forwarding")) == 0, "EndForward did not release the reservation");
  }

  // regression: RequestModel used to install a single `wanted` string, so a second
  // request overwrote the first (last-request-wins). Jobs are now FIFO; same-preset
  // requests join the tail only.
  private static void RequestModelQueuesSynchronously()
  {
    Manager m = NewManager();
    m.RequestModel("qwen4-ud-q8-512k");
    Assert(Jobs(m).Count == 1 && (string)JobGet(Jobs(m)[0], "Preset") == "qwen4-ud-q8-512k",
      "first request was not queued synchronously");
    m.RequestModel("1080ti-gyro-s-k8v4-256k");
    Assert(Jobs(m).Count == 2, "second request did not get its own queue entry");
    Assert((string)JobGet(Jobs(m)[0], "Preset") == "qwen4-ud-q8-512k"
      && (string)JobGet(Jobs(m)[1], "Preset") == "1080ti-gyro-s-k8v4-256k",
      "FIFO order is wrong");
    m.RequestModel("qwen4-ud-q8-512k");
    Assert(Jobs(m).Count == 3, "a request for a model ahead of another job must queue behind it");
    m.RequestModel("qwen4-ud-q8-512k");
    Assert(Jobs(m).Count == 3, "same-preset request must join the tail job");
    Assert(m.CancelRequest(), "cancel must report queued work");
    Assert(Jobs(m).Count == 0, "cancel did not clear the queue");
    Assert(!m.CancelRequest(), "cancelling an empty queue must report false");
  }

  // custom launches now live in the same FIFO queue as normal requests: they are
  // queued synchronously and never bypass jobs already waiting.
  private static void RequestCustomYields()
  {
    Manager m = NewManager();
    LaunchSpec c = new LaunchSpec();
    c.Preset = "custom-test";
    c.Model = "Gyro-M";
    c.Context = "256k";
    object swapGate = Get(m, "swapGate");
    Monitor.Enter(swapGate);
    try {
      m.RequestCustom(c);
      Assert(Jobs(m).Count == 1 && (string)JobGet(Jobs(m)[0], "Preset") == "custom-test",
        "custom card was not queued synchronously");
      Assert((bool)JobGet(Jobs(m)[0], "Custom"), "custom job flag is missing");
      m.RequestModel("qwen4-ud-q8-512k");
      Assert(Jobs(m).Count == 2, "model request must queue behind the custom card");
      Assert((string)JobGet(Jobs(m)[0], "Preset") == "custom-test"
        && (string)JobGet(Jobs(m)[1], "Preset") == "qwen4-ud-q8-512k",
        "FIFO order broken");
      Assert(Get(m, "active") == null, "queued cards must not claim active before the worker");
      Assert(m.Phase == "", "queued cards must not claim phase before the worker");
    } finally {
      Monitor.Exit(swapGate);
    }
    m.CancelRequest();
  }
}

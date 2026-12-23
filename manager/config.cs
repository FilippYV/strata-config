// Config and group loading (router.json + groups.json).
using System;
using System.Collections.Generic;
using System.IO;

namespace StrataManager
{
  internal sealed class Spec
  {
    public string Id;
    public string Preset;
    public string Canonical;
    public string Name;
    public int Context;
    public bool Image;
    public bool Clock;
    public bool PresetMissing;
    // full `strata launch ...` argument list (without the "launch" verb);
    // empty means "start by --preset", the old behaviour
    public List<string> Launch = new List<string>();
  }

  internal sealed class Group
  {
    public string Name;
    public string Default;
    public List<Spec> Items = new List<Spec>();
  }

  internal sealed class Config
  {
    public int PublicPort = 8080;
    public int EnginePort = 8081;
    public string EngineAccess = "local";
    public string StrataCmd = @"G:\strata\terminal\current\bin\strata.cmd";
    public string ApiKeyFile = @"G:\strata\api-key.txt";
    public string WorkDir = @"G:\strata";
    public int SwapTimeoutSeconds = 120;
    // how long a model request may wait in the FIFO queue behind other requests;
    // the load timeout above starts only when its job actually begins loading
    public int QueueTimeoutSeconds = 300;
    // forwarded model requests: a big-context prefill can take many minutes, so the
    // proxy must not use a fixed 300 s timeout
    public int ForwardTimeoutSeconds = 900;
    // after `strata launch` returns, how long to wait for /v1/models or /health
    // to report the model loaded (the CLI normally blocks until ready)
    public int StartReadyTimeoutSeconds = 120;
    public int StatusPollMs = 2000;
    public int MetricsPollMs = 1000;
    public int GpuPollMs = 5000;
    public bool IdleEnabled = false;
    public int IdleMinutes = 15;
    // the first model request after every engine start runs a short chat first: a cold
    // engine reads the experts it needs from the files (one thread, low CPU, seconds of
    // stall) instead of hitting the RAM/VRAM caches the way later requests do
    public bool WarmupOnLoad = true;
    public int WarmupMaxTokens = 160;
    // the warm-up prompt is padded to about this many tokens: the cold prefill path
    // (reading experts for the prompt) is what the first real request pays for
    public int WarmupPrefillTokens = 1024;
    public string WarmupPrompt = "Write a numbered list of 40 short items about caching.";
    public int WarmupTimeoutSeconds = 120;
    public string ClockTask = "strata-p100-lock";
    public string ClockArgs = "-i 0 -ac 715,1328";
    public string ClockScript = @"G:\strata\scripts\free-gpu.bat";
    public string GroupsFile = @"G:\strata\manager\groups.json";
    public string LogFile = @"G:\strata\manager\swaps.log";
    public string DashboardUrl = "http://127.0.0.1:8090/";
    public string SourcePath = "";
    public string ManagerDir = "";
    public string ConfigProfile = "";
    public Dictionary<string, string> CanonicalDefault = new Dictionary<string, string>();
    public List<Spec> Models = new List<Spec>();
    public List<Group> LoadedGroups = new List<Group>();
    public string Error = "";
  }

  internal static class Loader
  {
    public static Config LoadConfig(string path)
    {
      Config c = new Config();
      c.SourcePath = path;
      try {
        string dir = Path.GetDirectoryName(path);
        c.ManagerDir = string.IsNullOrEmpty(dir) ? "." : dir;
        Dictionary<string, object> d = Json.Parse(File.ReadAllText(path));
        if (d == null) { c.Error = "router.json is empty"; return c; }
        ParseRouter(d, c);
      } catch (Exception e) {
        c.Error = "router.json: " + e.Message;
      }
      return c;
    }

    public static void ParseRouter(Dictionary<string, object> d, Config c)
    {
      c.PublicPort = Json.Int(d, "public_port", c.PublicPort);
      c.EnginePort = Json.Int(d, "engine_port", c.EnginePort);
      c.EngineAccess = Json.Str(d, "engine_access", c.EngineAccess);
      c.StrataCmd = Json.Str(d, "strata_cmd", c.StrataCmd);
      c.ApiKeyFile = Json.Str(d, "api_key_file", c.ApiKeyFile);
      c.WorkDir = Json.Str(d, "work_dir", c.WorkDir);
      c.SwapTimeoutSeconds = Json.Int(d, "swap_timeout_s", c.SwapTimeoutSeconds);
      c.QueueTimeoutSeconds = Json.Int(d, "queue_timeout_s", c.QueueTimeoutSeconds);
      c.ForwardTimeoutSeconds = Json.Int(d, "forward_timeout_s", c.ForwardTimeoutSeconds);
      c.StartReadyTimeoutSeconds = Json.Int(d, "start_ready_timeout_s", c.StartReadyTimeoutSeconds);
      c.StatusPollMs = Json.Int(d, "status_poll_ms", c.StatusPollMs);
      c.MetricsPollMs = Json.Int(d, "metrics_poll_ms", c.MetricsPollMs);
      c.GpuPollMs = Json.Int(d, "gpu_poll_ms", c.GpuPollMs);
      c.IdleEnabled = Json.Bool(d, "idle_enabled", c.IdleEnabled);
      c.IdleMinutes = Json.Int(d, "idle_minutes", c.IdleMinutes);
      c.WarmupOnLoad = Json.Bool(d, "warmup_on_load", c.WarmupOnLoad);
      c.WarmupMaxTokens = Json.Int(d, "warmup_max_tokens", c.WarmupMaxTokens);
      c.WarmupPrefillTokens = Json.Int(d, "warmup_prefill_tokens", c.WarmupPrefillTokens);
      c.WarmupPrompt = Json.StrOr(d, "warmup_prompt", c.WarmupPrompt);
      c.WarmupTimeoutSeconds = Json.Int(d, "warmup_timeout_s", c.WarmupTimeoutSeconds);
      c.ClockTask = Json.StrOr(d, "clock_task", c.ClockTask);
      c.ClockArgs = Json.StrOr(d, "clock_args", c.ClockArgs);
      c.ClockScript = Json.Str(d, "clock_script", c.ClockScript);
      c.GroupsFile = Json.Str(d, "groups_file", c.GroupsFile);
      c.LogFile = Json.Str(d, "log", c.LogFile);
      c.DashboardUrl = Json.Str(d, "dashboard_url", c.DashboardUrl);
      c.ConfigProfile = Json.Str(d, "current_profile", c.ConfigProfile);
      Dictionary<string, object> cd = Json.Dict(Json.Get(d, "canonical_default"));
      if (cd != null)
        foreach (KeyValuePair<string, object> kv in cd)
          if (kv.Value is string) c.CanonicalDefault[kv.Key] = (string)kv.Value;
      foreach (object o in Json.List(Json.Get(d, "models"))) {
        Dictionary<string, object> m = Json.Dict(o);
        if (m == null) continue;
        Spec s = new Spec();
        s.Id = Json.Str(m, "id", "");
        s.Preset = Json.Str(m, "preset", "");
        s.Canonical = Json.Str(m, "canonical", "");
        s.Name = Json.Str(m, "name", s.Id);
        s.Context = Json.Int(m, "context", 0);
        s.Image = Json.Bool(m, "image", false);
        s.Clock = Json.Bool(m, "clock", false);
        foreach (object a in Json.List(Json.Get(m, "launch")))
          if (a is string && ((string)a).Length > 0) s.Launch.Add((string)a);
        if (s.Id.Length > 0 && s.Preset.Length > 0 && s.Canonical.Length > 0) c.Models.Add(s);
      }
      if (c.Models.Count == 0 && c.Error.Length == 0) c.Error = "router.json has no models";
    }

    public static void SaveConfig(Config c)
    {
      Dictionary<string, object> d = new Dictionary<string, object>();
      d["public_port"] = c.PublicPort;
      d["engine_port"] = c.EnginePort;
      d["engine_access"] = c.EngineAccess;
      d["strata_cmd"] = c.StrataCmd;
      d["api_key_file"] = c.ApiKeyFile;
      d["work_dir"] = c.WorkDir;
      d["swap_timeout_s"] = c.SwapTimeoutSeconds;
      d["queue_timeout_s"] = c.QueueTimeoutSeconds;
      d["forward_timeout_s"] = c.ForwardTimeoutSeconds;
      d["start_ready_timeout_s"] = c.StartReadyTimeoutSeconds;
      d["status_poll_ms"] = c.StatusPollMs;
      d["metrics_poll_ms"] = c.MetricsPollMs;
      d["gpu_poll_ms"] = c.GpuPollMs;
      d["idle_enabled"] = c.IdleEnabled;
      d["idle_minutes"] = c.IdleMinutes;
      d["warmup_on_load"] = c.WarmupOnLoad;
      d["warmup_max_tokens"] = c.WarmupMaxTokens;
      d["warmup_prefill_tokens"] = c.WarmupPrefillTokens;
      d["warmup_prompt"] = c.WarmupPrompt;
      d["warmup_timeout_s"] = c.WarmupTimeoutSeconds;
      d["clock_task"] = c.ClockTask;
      d["clock_args"] = c.ClockArgs;
      d["clock_script"] = c.ClockScript;
      d["groups_file"] = c.GroupsFile;
      d["log"] = c.LogFile;
      d["dashboard_url"] = c.DashboardUrl;
      if (c.ConfigProfile.Length > 0) d["current_profile"] = c.ConfigProfile;
      Dictionary<string, object> cd = new Dictionary<string, object>();
      foreach (KeyValuePair<string, string> kv in c.CanonicalDefault) cd[kv.Key] = kv.Value;
      if (cd.Count > 0) d["canonical_default"] = cd;
      List<object> models = new List<object>();
      foreach (Spec s in c.Models) {
        Dictionary<string, object> m = new Dictionary<string, object>();
        m["id"] = s.Id; m["preset"] = s.Preset; m["canonical"] = s.Canonical; m["name"] = s.Name;
        m["context"] = s.Context; m["image"] = s.Image; m["clock"] = s.Clock;
        if (s.Launch != null && s.Launch.Count > 0) {
          List<object> la = new List<object>();
          foreach (string a in s.Launch) la.Add(a);
          m["launch"] = la;
        }
        models.Add(m);
      }
      d["models"] = models;
      WriteFileAtomic(c.SourcePath, Json.Ser.Serialize(d));
    }

    public static void SaveGroups(Config c)
    {
      Dictionary<string, object> d = new Dictionary<string, object>();
      d["groups"] = GroupsToData(c.LoadedGroups);
      WriteFileAtomic(c.GroupsFile, Json.Ser.Serialize(d));
    }

    public static object GroupsToData(List<Group> groups)
    {
      List<object> arr = new List<object>();
      foreach (Group g in groups) {
        Dictionary<string, object> gd = new Dictionary<string, object>();
        gd["name"] = g.Name;
        gd["default"] = g.Default;
        List<object> ids = new List<object>();
        foreach (Spec s in g.Items) if (s != null && s.Id.Length > 0) ids.Add(s.Id);
        gd["items"] = ids;
        arr.Add(gd);
      }
      return arr;
    }

    public static void WriteFileAtomic(string path, string text)
    {
      string tmp = path + ".tmp";
      File.WriteAllText(tmp, text, new System.Text.UTF8Encoding(false));
      if (File.Exists(path)) {
        File.Copy(path, path + ".bak", true);
        File.Replace(tmp, path, null);
      } else {
        File.Move(tmp, path);
      }
    }


    public static List<Group> LoadGroups(Config c)
    {
      List<Group> groups = new List<Group>();
      try {
        Dictionary<string, object> d = Json.Parse(File.ReadAllText(c.GroupsFile));
        groups = GroupsFromData(Json.List(Json.Get(d, "groups")), ByIdMap(c));
        if (groups.Count == 0) throw new Exception("no usable groups");
      } catch (Exception e) {
        c.Error = (c.Error.Length > 0 ? c.Error + "; " : "") + "groups.json: " + e.Message;
      }
      if (groups.Count == 0) {
        Group gr = new Group();
        gr.Name = "All";
        gr.Items = new List<Spec>(c.Models);
        if (c.Models.Count > 0) gr.Default = c.Models[0].Id;
        groups.Add(gr);
      }
      c.LoadedGroups = groups;
      return groups;
    }

    public static Dictionary<string, Spec> ByIdMap(Config c)
    {
      Dictionary<string, Spec> byId = new Dictionary<string, Spec>();
      foreach (Spec s in c.Models) byId[s.Id] = s;
      return byId;
    }

    public static List<Group> GroupsFromData(List<object> arr, Dictionary<string, Spec> byId)
    {
      List<Group> groups = new List<Group>();
      foreach (object o in arr) {
        Dictionary<string, object> g = Json.Dict(o);
        if (g == null) continue;
        Group gr = new Group();
        gr.Name = Json.Str(g, "name", "group");
        gr.Default = Json.Str(g, "default", "");
        foreach (object i in Json.List(Json.Get(g, "items"))) {
          if (!(i is string)) continue;
          Spec s;
          if (byId.TryGetValue((string)i, out s)) gr.Items.Add(s);
        }
        if (gr.Items.Count > 0) groups.Add(gr);
      }
      return groups;
    }

    public static string ReadApiKey(string path)
    {
      try {
        string s = File.ReadAllText(path).Trim();
        return s.Length == 0 ? null : s;
      } catch { return null; }
    }
  }
}

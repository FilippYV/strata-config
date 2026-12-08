// Config profiles: named snapshots of router.json + groups.json in profiles\*.json.
// A profile file = {"name": "...", "saved": "...", "router": {...}, "groups": {...}}.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace StrataManager
{
  internal static class Profiles
  {
    public static string Dir(Config c)
    {
      string baseDir = string.IsNullOrEmpty(c.ManagerDir) ? "." : c.ManagerDir;
      return Path.Combine(baseDir, "profiles");
    }

    public static List<string> List(Config c)
    {
      List<string> res = new List<string>();
      try {
        string dir = Dir(c);
        if (Directory.Exists(dir))
          foreach (string f in Directory.GetFiles(dir, "*.json"))
            if (!f.EndsWith(".tmp"))
              res.Add(Path.GetFileNameWithoutExtension(f));
      } catch { }
      res.Sort(StringComparer.OrdinalIgnoreCase);
      return res;
    }

    public static string CleanName(string name)
    {
      if (name == null) return "";
      string s = new Regex("[^A-Za-z0-9_\\- ]+").Replace(name.Trim(), "_");
      return s.Length == 0 ? "" : s.Substring(0, Math.Min(48, s.Length));
    }

    // snapshot the current router.json + groups.json into profiles\<name>.json
    public static string Save(Config c, string name)
    {
      string clean = CleanName(name);
      if (clean.Length == 0) return "profile name is empty";
      try {
        Dictionary<string, object> router = Json.Parse(File.ReadAllText(c.SourcePath));
        if (router == null) return "router.json is not readable";
        Dictionary<string, object> groups = Json.Parse(File.ReadAllText(c.GroupsFile));
        Dictionary<string, object> prof = new Dictionary<string, object>();
        prof["name"] = clean;
        prof["saved"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        prof["router"] = router;
        prof["groups"] = groups;
        Directory.CreateDirectory(Dir(c));
        File.WriteAllText(Path.Combine(Dir(c), clean + ".json"),
          Json.Ser.Serialize(prof), new System.Text.UTF8Encoding(false));
        return "";
      } catch (Exception e) {
        return "profile save: " + e.Message;
      }
    }

    // copy a profile over router.json / groups.json (with .bak); caller reloads from disk
    public static string Load(Config c, string name)
    {
      string clean = CleanName(name);
      try {
        string path = Path.Combine(Dir(c), clean + ".json");
        if (!File.Exists(path)) return "profile not found: " + clean;
        Dictionary<string, object> d = Json.Parse(File.ReadAllText(path));
        if (d == null) return "profile is empty: " + clean;
        Dictionary<string, object> r = Json.Dict(Json.Get(d, "router"));
        Dictionary<string, object> g = Json.Dict(Json.Get(d, "groups"));
        if (r == null) return "profile has no router section: " + clean;
        r["current_profile"] = clean;
        Loader.WriteFileAtomic(c.SourcePath, Json.Ser.Serialize(r));
        if (g != null) Loader.WriteFileAtomic(c.GroupsFile, Json.Ser.Serialize(g));
        return "";
      } catch (Exception e) {
        return "profile load: " + e.Message;
      }
    }

    public static string Delete(Config c, string name)
    {
      try {
        string path = Path.Combine(Dir(c), CleanName(name) + ".json");
        if (!File.Exists(path)) return "profile not found: " + CleanName(name);
        File.Delete(path);
        return "";
      } catch (Exception e) {
        return "profile delete: " + e.Message;
      }
    }
  }
}

// Launch cards: parse/emit `strata launch` argument lists and import/export .bat cards.
// A model's launch list in router.json is the source of truth; the .bat files are
// round-trippable views of the same list.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace StrataManager
{
  internal sealed class LaunchSpec
  {
    public string Preset = "";
    public string Family = "";
    public string Model = "";
    public string ModelPath = "";
    public string DataDir = "";
    public string Context = "";
    public string Kv = "";
    public string Vision = "";
    public string Drafting = "";
    public string GpuRoles = "";
    public string GpuList = "";
    public string Parallel = "";
    public string Mtp = "";
    public string Speed = "";
    public string Tune = "";
    public string Access = "";
    public string Port = "";
    public string ApiKeyEnv = "";
    public List<string[]> Sets = new List<string[]>();
    public List<string> Extras = new List<string>();

    // where the card lives ("" when it was never bound to a .bat file)
    public string BatPath = "";
    public string Comment = "";

    private static readonly HashSet<string> BoolFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
      "--restart", "--yes", "--no-tui", "--open", "--full-quality", "--retune",
      "--tune-allow-small", "--move-data", "--no-api-key", "--new-key"
    };

    public static LaunchSpec FromArgs(List<string> args)
    {
      LaunchSpec s = new LaunchSpec();
      if (args == null) return s;
      for (int i = 0; i < args.Count; i++) {
        string a = args[i];
        if (a == "%*") continue;
        if (!a.StartsWith("--")) { s.Extras.Add(a); continue; }
        string flag = a;
        string val = null;
        int eq = a.IndexOf('=');
        if (eq > 0) { flag = a.Substring(0, eq); val = a.Substring(eq + 1); }
        bool known = true;
        switch (flag.ToLowerInvariant()) {
          case "--save-preset": if (val == null) val = Next(args, ref i); s.Preset = val ?? ""; break;
          case "--family": if (val == null) val = Next(args, ref i); s.Family = val ?? ""; break;
          case "--model": if (val == null) val = Next(args, ref i); s.Model = val ?? ""; break;
          case "--model-path": if (val == null) val = Next(args, ref i); s.ModelPath = val ?? ""; break;
          case "--data-dir": if (val == null) val = Next(args, ref i); s.DataDir = val ?? ""; break;
          case "--context": if (val == null) val = Next(args, ref i); s.Context = val ?? ""; break;
          case "--kv": if (val == null) val = Next(args, ref i); s.Kv = val ?? ""; break;
          case "--vision": if (val == null) val = Next(args, ref i); s.Vision = val ?? ""; break;
          case "--drafting": if (val == null) val = Next(args, ref i); s.Drafting = val ?? ""; break;
          case "--gpu-roles": if (val == null) val = Next(args, ref i); s.GpuRoles = val ?? ""; break;
          case "--gpu": if (val == null) val = Next(args, ref i); s.GpuList = val ?? ""; break;
          case "--parallel": if (val == null) val = Next(args, ref i); s.Parallel = val ?? ""; break;
          case "--mtp": if (val == null) val = Next(args, ref i); s.Mtp = val ?? ""; break;
          case "--speed": if (val == null) val = Next(args, ref i); s.Speed = val ?? ""; break;
          case "--tune": if (val == null) val = Next(args, ref i); s.Tune = val ?? ""; break;
          case "--access": if (val == null) val = Next(args, ref i); s.Access = val ?? ""; break;
          case "--port": if (val == null) val = Next(args, ref i); s.Port = val ?? ""; break;
          case "--api-key-env": if (val == null) val = Next(args, ref i); s.ApiKeyEnv = val ?? ""; break;
          case "--set":
            if (val == null) { string kv = Next(args, ref i); if (kv != null) { int j = kv.IndexOf('='); if (j > 0) s.Sets.Add(new string[] { kv.Substring(0, j), kv.Substring(j + 1) }); else s.Extras.Add(kv); } }
            else { int j = val.IndexOf('='); s.Sets.Add(new string[] { val.Substring(0, j), val.Substring(j + 1) }); }
            break;
          default:
            if (BoolFlags.Contains(flag)) { known = false; break; } // drop: the manager supplies these
            known = false;
            s.Extras.Add(a);
            if (val == null && i + 1 < args.Count && !args[i + 1].StartsWith("--") && args[i + 1] != "%*")
              s.Extras.Add(args[++i]);
            break;
        }
        if (!known && val != null) { /* value already embedded in a */ }
      }
      return s;
    }

    private static string Next(List<string> args, ref int i)
    {
      if (i + 1 >= args.Count) return null;
      string v = args[i + 1];
      if (v == "%*") return null;
      i++;
      return v;
    }

    public List<string> ToArgs()
    {
      List<string> a = new List<string>();
      Add(a, "--save-preset", Preset);
      Add(a, "--family", Family);
      Add(a, "--model", Model);
      if (ModelPath.Length > 0) { a.Add("--model-path"); a.Add(ModelPath); }
      Add(a, "--data-dir", DataDir);
      Add(a, "--context", Context);
      Add(a, "--kv", Kv);
      Add(a, "--vision", Vision);
      Add(a, "--drafting", Drafting);
      Add(a, "--gpu-roles", GpuRoles);
      Add(a, "--gpu", GpuList);
      Add(a, "--parallel", Parallel);
      Add(a, "--mtp", Mtp);
      Add(a, "--speed", Speed);
      Add(a, "--tune", Tune);
      foreach (string[] kv in Sets) { a.Add("--set"); a.Add(kv[0] + "=" + kv[1]); }
      Add(a, "--access", Access);
      Add(a, "--port", Port);
      Add(a, "--api-key-env", ApiKeyEnv);
      foreach (string e in Extras) a.Add(e);
      a.Add("--restart");
      a.Add("--yes");
      a.Add("--no-tui");
      return a;
    }

    private static void Add(List<string> a, string flag, string val)
    {
      if (string.IsNullOrEmpty(val)) return;
      a.Add(flag);
      a.Add(val);
    }

    public string Set(string key)
    {
      foreach (string[] kv in Sets) if (string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase)) return kv[1];
      return "";
    }

    public void SetValue(string key, string val)
    {
      foreach (string[] kv in Sets)
        if (string.Equals(kv[0], key, StringComparison.OrdinalIgnoreCase)) {
          if (string.IsNullOrEmpty(val)) Sets.Remove(kv);
          else kv[1] = val;
          return;
        }
      if (!string.IsNullOrEmpty(val)) Sets.Add(new string[] { key, val });
    }

    // ---------- token handling ------------------------------------------------

    public static List<string> Tokenize(string s)
    {
      List<string> res = new List<string>();
      StringBuilder cur = new StringBuilder();
      bool have = false, q = false;
      foreach (char ch in s) {
        if (q) {
          if (ch == '"') q = false; else cur.Append(ch);
        } else if (ch == '"') {
          q = true; have = true;
        } else if (ch == ' ' || ch == '\t') {
          if (have) { res.Add(cur.ToString()); cur.Length = 0; have = false; }
        } else {
          cur.Append(ch); have = true;
        }
      }
      if (have) res.Add(cur.ToString());
      return res;
    }

    // command-line quoting for a .cmd wrapper (values with no specials stay bare)
    public static string Quote(string s)
    {
      if (string.IsNullOrEmpty(s)) return "\"\"";
      if (s.IndexOf(' ') < 0 && s.IndexOf('\t') < 0 && s.IndexOf('"') < 0 &&
          s.IndexOf('&') < 0 && s.IndexOf('|') < 0 && s.IndexOf('<') < 0 && s.IndexOf('>') < 0)
        return s;
      return "\"" + s.Replace("\"", "\\\"") + "\"";
    }

    // ---------- .bat cards ----------------------------------------------------

    public static string FindBat(string workDir, string preset)
    {
      if (string.IsNullOrEmpty(workDir) || string.IsNullOrEmpty(preset)) return null;
      foreach (string sub in new string[] { "good", "good_uncensured", "scripts" }) {
        string dir = Path.Combine(workDir, sub);
        if (!Directory.Exists(dir)) continue;
        string[] files;
        try { files = Directory.GetFiles(dir, "*.bat"); } catch { continue; }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string f in files) {
          try {
            string text = File.ReadAllText(f);
            Match m = Regex.Match(text, @"--save-preset\s+(""?)([^\s""]+)\1");
            if (m.Success && string.Equals(m.Groups[2].Value, preset, StringComparison.OrdinalIgnoreCase))
              return f;
          } catch { }
        }
      }
      return null;
    }

    public static LaunchSpec LoadBat(string path)
    {
      string text = File.ReadAllText(path);
      List<string> lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
      string call = null;
      StringBuilder sb = null;
      foreach (string raw in lines) {
        string l = raw.TrimEnd();
        if (sb != null) {
          sb.Append(' ').Append(l.TrimEnd('^').TrimEnd());
          if (!l.EndsWith("^")) { call = sb.ToString(); sb = null; break; }
          continue;
        }
        if (l.TrimStart().StartsWith("call ", StringComparison.OrdinalIgnoreCase) &&
            l.IndexOf(" launch ", StringComparison.OrdinalIgnoreCase) >= 0) {
          if (!IsLaunchLine(l)) continue; // skip `launch --stop`, `launch --status`
          if (l.EndsWith("^")) { sb = new StringBuilder(l.TrimEnd('^').TrimEnd()); continue; }
          call = l;
          break;
        }
      }
      if (call == null) throw new Exception("no `call ... launch ...` line in " + Path.GetFileName(path));
      int at = call.IndexOf(" launch ", StringComparison.OrdinalIgnoreCase);
      string tail = call.Substring(at + 8);
      tail = Regex.Replace(tail, @"\s*%\*\s*$", "");
      LaunchSpec s = FromArgs(Tokenize(tail));
      s.BatPath = path;
      if (s.ModelPath.IndexOf("%MODELDIR%", StringComparison.OrdinalIgnoreCase) >= 0) {
        string resolved = ResolveModelDir(text);
        if (resolved.Length > 0) s.ModelPath = resolved;
      }
      List<string> rem = new List<string>();
      foreach (string raw in lines) {
        string l = raw.Trim();
        if (l.StartsWith("@echo", StringComparison.OrdinalIgnoreCase)) continue;
        if (!l.StartsWith("rem ", StringComparison.OrdinalIgnoreCase)) break;
        rem.Add(l.Substring(4));
      }
      s.Comment = string.Join("\n", rem.ToArray());
      return s;
    }

    // rewrites only the launch line, so hand-written headers/comments survive
    public static void SaveBat(string path, LaunchSpec s)
    {
      byte[] bom = null;
      string text = File.Exists(path) ? File.ReadAllText(path) : "";
      if (File.Exists(path)) {
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) bom = new byte[] { 0xEF, 0xBB, 0xBF };
      }
      string nl = text.IndexOf("\r\n") >= 0 ? "\r\n" : "\n";
      List<string> lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
      string modelDirToken = null;
      foreach (string v in ModelDirValues(text))
        if (PathEquals(v, s.ModelPath)) { modelDirToken = "%MODELDIR%"; break; }
      string line = "call \"%STRATA%\" launch " + BatArgs(s, modelDirToken) + " %*";
      int idx = -1;
      for (int i = 0; i < lines.Count; i++)
        if (lines[i].TrimStart().StartsWith("call ", StringComparison.OrdinalIgnoreCase) &&
            lines[i].IndexOf(" launch ", StringComparison.OrdinalIgnoreCase) >= 0 &&
            IsLaunchLine(lines[i])) { idx = i; break; }
      if (idx < 0) {
        StringBuilder nb = new StringBuilder();
        nb.Append("@echo off").Append(nl);
        if (s.Comment.Length > 0) {
          foreach (string c in s.Comment.Replace("\r\n", "\n").Split('\n')) nb.Append("rem ").Append(c).Append(nl);
        }
        nb.Append("rem GPU 1 (RTX 3080 Ti) = Main, GPU 0 (Tesla P100) = Helper.").Append(nl);
        nb.Append("set STRATA=G:\\strata\\terminal\\current\\bin\\strata.cmd").Append(nl);
        nb.Append("set STRATA_GGUF_PY=G:\\strata\\third_party\\llama.cpp-3cf03257f219afbe7334045ff7c6a06ac68c627d\\gguf-py").Append(nl);
        nb.Append("set /p STRATA_SERVER_KEY=<G:\\strata\\api-key.txt").Append(nl);
        nb.Append("nvidia-smi -i 0 -ac 715,1328 >nul 2>&1").Append(nl);
        nb.Append(line).Append(nl);
        text = nb.ToString();
      } else {
        string old = lines[idx];
        string indent = old.Substring(0, old.Length - old.TrimStart().Length);
        lines[idx] = indent + line;
        text = string.Join(nl, lines.ToArray());
      }
      string tmp = path + ".tmp";
      if (bom != null) File.WriteAllText(tmp, text, new UTF8Encoding(true));
      else File.WriteAllText(tmp, text, new UTF8Encoding(false));
      if (File.Exists(path)) {
        File.Copy(path, path + ".bak", true);
        File.Replace(tmp, path, null);
      } else {
        File.Move(tmp, path);
      }
      s.BatPath = path;
    }

    // the argument tail as it appears inside a .bat card (paths quoted, %MODELDIR% kept)
    public static string BatArgs(LaunchSpec s, string modelDirToken)
    {
      List<string> a = s.ToArgs();
      List<string> outa = new List<string>();
      for (int i = 0; i < a.Count; i++) {
        string t = a[i];
        if (t == "--model-path" && i + 1 < a.Count) {
          string v = a[++i];
          outa.Add(t);
          outa.Add(modelDirToken != null && PathEquals(v, s.ModelPath) ? "\"" + modelDirToken + "\"" : QuoteBat(v));
          continue;
        }
        if (t == "--data-dir" && i + 1 < a.Count) {
          outa.Add(t); outa.Add(QuoteBat(a[++i])); continue;
        }
        if (t == "--gpu-roles" && i + 1 < a.Count) {
          outa.Add(t); outa.Add("\"" + a[++i] + "\""); continue;
        }
        outa.Add(Quote(t));
      }
      return string.Join(" ", outa.ToArray());
    }

    private static string QuoteBat(string s)
    {
      if (s.StartsWith("%") && s.EndsWith("%")) return "\"" + s + "\"";
      return Quote(s);
    }

    // true for the real start line, false for `launch --stop` / `launch --status` helpers
    private static bool IsLaunchLine(string line)
    {
      string l = line.ToLowerInvariant();
      if (l.IndexOf("--stop", StringComparison.Ordinal) >= 0) return false;
      if (l.IndexOf("--status", StringComparison.Ordinal) >= 0) return false;
      return l.IndexOf("--save-preset", StringComparison.Ordinal) >= 0 ||
             l.IndexOf("--model", StringComparison.Ordinal) >= 0;
    }

    // every `set MODELDIR=...` value a card defines (the fallback pattern has two)
    public static List<string> ModelDirValues(string cardText)
    {
      List<string> res = new List<string>();
      foreach (string raw in (cardText ?? "").Replace("\r\n", "\n").Split('\n')) {
        Match m = Regex.Match(raw, @"(?:^|\s)set\s+""?MODELDIR=(?<v>[^""\s]+)", RegexOptions.IgnoreCase);
        if (m.Success) res.Add(m.Groups["v"].Value.Trim());
      }
      return res;
    }

    // picks the MODELDIR value that exists on disk, else the first one
    public static string ResolveModelDir(string cardText)
    {
      List<string> vals = ModelDirValues(cardText);
      foreach (string v in vals) { try { if (Directory.Exists(v)) return v; } catch { } }
      return vals.Count > 0 ? vals[0] : "";
    }

    private static bool PathEquals(string a, string b)
    {
      if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
      try {
        return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),
          StringComparison.OrdinalIgnoreCase);
      } catch {
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
      }
    }
  }
}

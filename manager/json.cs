// JSON helpers for the manager: JavaScriptSerializer + small typed accessors.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace StrataManager
{
  internal static class Json
  {
    public static readonly JavaScriptSerializer Ser = new JavaScriptSerializer();

    static Json() { Ser.MaxJsonLength = 1 << 26; }

    public static Dictionary<string, object> Parse(string text)
    {
      if (string.IsNullOrEmpty(text)) return null;
      int a = text.IndexOf('{');
      int b = text.LastIndexOf('}');
      if (a < 0 || b <= a) return null;
      try { return Ser.Deserialize<Dictionary<string, object>>(text.Substring(a, b - a + 1)); }
      catch { return null; }
    }

    public static object Get(Dictionary<string, object> d, string key)
    {
      if (d == null) return null;
      object v;
      return d.TryGetValue(key, out v) ? v : null;
    }

    public static Dictionary<string, object> Dict(object o)
    {
      return o as Dictionary<string, object>;
    }

    public static List<object> List(object o)
    {
      List<object> res = new List<object>();
      if (o == null) return res;
      if (o is string) return res;
      var en = o as System.Collections.IEnumerable;
      if (en == null) return res;
      foreach (object x in en) res.Add(x);
      return res;
    }

    public static string Str(Dictionary<string, object> d, string key, string def)
    {
      object o = Get(d, key);
      if (o == null || o is string) return (string)o ?? def;
      return Convert.ToString(o, CultureInfo.InvariantCulture);
    }

    // like Str, but an empty/whitespace value counts as "not set" and falls back to def:
    // router.json carries "clock_args":"" from older saves, and the bare default must
    // not be silently replaced by an empty CLI argument line
    public static string StrOr(Dictionary<string, object> d, string key, string def)
    {
      string s = Str(d, key, null);
      return s == null || s.Trim().Length == 0 ? def : s;
    }

    public static double Num(Dictionary<string, object> d, string key, double def)
    {
      object o = Get(d, key);
      if (o == null) return def;
      if (o is string) {
        double v;
        return double.TryParse((string)o, NumberStyles.Any, CultureInfo.InvariantCulture, out v) ? v : def;
      }
      try { return Convert.ToDouble(o, CultureInfo.InvariantCulture); }
      catch { return def; }
    }

    public static int Int(Dictionary<string, object> d, string key, int def)
    {
      return (int)Num(d, key, def);
    }

    public static bool Bool(Dictionary<string, object> d, string key, bool def)
    {
      object o = Get(d, key);
      if (o == null) return def;
      if (o is bool) return (bool)o;
      if (o is string) {
        string s = ((string)o).Trim().ToLowerInvariant();
        if (s == "true" || s == "1" || s == "yes" || s == "on") return true;
        if (s == "false" || s == "0" || s == "no" || s == "off") return false;
        return def;
      }
      try { return Convert.ToDouble(o, CultureInfo.InvariantCulture) != 0; }
      catch { return def; }
    }

    public static bool Has(Dictionary<string, object> d, string key, string wanted)
    {
      foreach (object o in List(Get(d, key)))
        if (o is string && (string)o == wanted) return true;
      return false;
    }

    // metrics history arrives either as a space-separated string or as a JSON array
    // (the engine's current /metrics returns {"history":{"tok_s":[...],...}})
    public static double[] Numbers(object o)
    {
      if (o == null) return new double[0];
      string s = o as string;
      if (s != null) {
        string[] parts = s.Split(new char[] { ' ', '\n', '\r', '\t', ',' },
          StringSplitOptions.RemoveEmptyEntries);
        List<double> r = new List<double>();
        foreach (string p in parts) {
          double v;
          if (double.TryParse(p, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) r.Add(v);
        }
        return r.ToArray();
      }
      var arr = o as System.Collections.IEnumerable;
      if (arr != null) {
        List<double> res = new List<double>();
        foreach (object x in arr) {
          if (x == null) continue;
          double v;
          try { v = Convert.ToDouble(x, CultureInfo.InvariantCulture); }
          catch { continue; }
          if (!double.IsNaN(v) && !double.IsInfinity(v)) res.Add(v);
        }
        return res.ToArray();
      }
      return new double[0];
    }

    public static double LastNonZero(double[] a)
    {
      for (int i = a.Length - 1; i >= 0; i--) if (a[i] > 0) return a[i];
      return 0;
    }
  }
}

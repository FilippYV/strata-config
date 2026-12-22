// Strata CPU temperature poller: a Windows service (LocalSystem) that reads CPU
// package temperature via LibreHardwareMonitorLib + PawnIO and writes
// %ProgramData%\Strata\cpu-temp.json for the manager dashboard.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using LibreHardwareMonitor.Hardware;

namespace StrataCpuTemp
{
  internal sealed class Reading
  {
    public HardwareType HwType;
    public string HwName;
    public string SensorName;
    public double Value;
  }

  public sealed class CpuTempService : ServiceBase
  {
    private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
    private readonly string dataDir;
    private readonly string outFile;
    private readonly string logFile;
    private Thread worker;
    private string lastLoggedError = "";
    private int logBytes;

    public string OutFile { get { return outFile; } }

    public CpuTempService()
    {
      ServiceName = "StrataCpuTemp";
      CanStop = true;
      CanShutdown = true;
      AutoLog = true;
      dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Strata");
      outFile = Path.Combine(dataDir, "cpu-temp.json");
      logFile = Path.Combine(dataDir, "cpu-temp.log");
    }

    protected override void OnStart(string[] args)
    {
      StartWorker();
    }

    protected override void OnStop()
    {
      StopWorker();
    }

    public void StartWorker()
    {
      if (worker != null && worker.IsAlive) return;
      stopEvent.Reset();
      worker = new Thread(Loop);
      worker.IsBackground = true;
      worker.Name = "CpuTempPoll";
      worker.Start();
    }

    public void StopWorker()
    {
      stopEvent.Set();
      if (worker != null) worker.Join(5000);
    }

    private void Loop()
    {
      Computer computer = null;
      while (!stopEvent.WaitOne(0)) {
        try {
          if (computer == null) {
            computer = new Computer();
            computer.IsCpuEnabled = true;
            computer.IsMotherboardEnabled = true;
            computer.Open();
            Log("opened LibreHardwareMonitor computer");
          }
          double temp;
          string source;
          string error;
          double power;
          string powerSource;
          bool hasPower = TryReadCpuPower(computer, out power, out powerSource);
          if (TryReadCpuTemp(computer, out temp, out source, out error)) {
            WriteState(true, temp, source, hasPower ? (double?)power : null, hasPower ? powerSource : "", "");
            lastLoggedError = "";
          } else {
            WriteState(false, 0, "", null, "", error);
            if (error != lastLoggedError) {
              lastLoggedError = error;
              Log("no temperature: " + error);
            }
          }
        } catch (Exception ex) {
          WriteStateSafe(false, 0, "", null, "", ex.Message);
          Log("error: " + ex.Message);
          try { if (computer != null) computer.Close(); } catch { }
          computer = null;
        }
        // poll every 2 s; wait in slices so Stop does not hang
        if (stopEvent.WaitOne(2000)) break;
      }
      try { if (computer != null) computer.Close(); } catch { }
    }

    private static bool TryReadCpuTemp(Computer computer, out double temp, out string source, out string error)
    {
      temp = 0;
      source = "";
      error = "";
      List<Reading> readings = new List<Reading>();
      foreach (IHardware hw in computer.Hardware) Collect(hw, readings);
      int total = 0;
      Reading best = null;
      int bestScore = -1;
      foreach (Reading r in readings) {
        if (r.Value < -40 || r.Value > 150) continue;
        total++;
        string sn = r.SensorName ?? "";
        int score = 0;
        if (r.HwType == HardwareType.Cpu) {
          if (string.Equals(sn, "CPU Package", StringComparison.OrdinalIgnoreCase)) score = 100;
          else if (sn.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sn.IndexOf("Tctl", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   sn.IndexOf("Tdie", StringComparison.OrdinalIgnoreCase) >= 0) score = 90;
          else if (string.Equals(sn, "Core Max", StringComparison.OrdinalIgnoreCase)) score = 80;
          else if (sn.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) score = 60;
        } else if (r.HwType == HardwareType.Motherboard || r.HwType == HardwareType.SuperIO) {
          if (sn.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0) score = 50;
        } else {
          if (sn.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0) score = 40;
        }
        if (score == 0) continue;
        if (score > bestScore || (score == bestScore && best != null && r.Value > best.Value)) {
          best = r;
          bestScore = score;
        }
      }
      if (best == null) {
        error = total > 0
          ? ("no CPU temperature among " + total + " temperature sensors (PawnIO installed? running as admin?)")
          : "no temperature sensors returned (PawnIO driver not installed or not accessible)";
        return false;
      }
      temp = best.Value;
      source = best.SensorName;
      return true;
    }

    private static void Collect(IHardware hw, List<Reading> readings)
    {
      try { hw.Update(); } catch { }
      foreach (ISensor s in hw.Sensors) {
        if (s.SensorType != SensorType.Temperature) continue;
        if (!s.Value.HasValue) continue;
        double v = s.Value.Value;
        if (double.IsNaN(v) || double.IsInfinity(v)) continue;
        string sn = s.Name ?? "";
        if (sn.IndexOf("Distance", StringComparison.OrdinalIgnoreCase) >= 0) continue;
        Reading r = new Reading();
        r.HwType = hw.HardwareType;
        r.HwName = hw.Name ?? "";
        r.SensorName = sn;
        r.Value = v;
        readings.Add(r);
      }
      foreach (IHardware sub in hw.SubHardware) Collect(sub, readings);
    }

    private static bool TryReadCpuPower(Computer computer, out double power, out string source)
    {
      power = 0;
      source = "";
      List<Reading> readings = new List<Reading>();
      foreach (IHardware hw in computer.Hardware) CollectPower(hw, readings);
      Reading best = null;
      int bestScore = -1;
      foreach (Reading r in readings) {
        if (r.Value <= 0 || r.Value > 1000) continue;
        string sn = r.SensorName ?? "";
        int score = 0;
        if (r.HwType == HardwareType.Cpu) {
          if (string.Equals(sn, "CPU Package", StringComparison.OrdinalIgnoreCase)) score = 100;
          else if (sn.IndexOf("Package", StringComparison.OrdinalIgnoreCase) >= 0) score = 90;
          else if (sn.IndexOf("Core", StringComparison.OrdinalIgnoreCase) >= 0) score = 70;
          else if (sn.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0) score = 60;
        }
        if (score == 0) continue;
        if (score > bestScore || (score == bestScore && best != null && r.Value > best.Value)) {
          best = r;
          bestScore = score;
        }
      }
      if (best == null) return false;
      power = best.Value;
      source = best.SensorName;
      return true;
    }

    private static void CollectPower(IHardware hw, List<Reading> readings)
    {
      try { hw.Update(); } catch { }
      foreach (ISensor s in hw.Sensors) {
        if (s.SensorType != SensorType.Power) continue;
        if (!s.Value.HasValue) continue;
        double v = s.Value.Value;
        if (double.IsNaN(v) || double.IsInfinity(v) || v <= 0 || v > 1000) continue;
        Reading r = new Reading();
        r.HwType = hw.HardwareType;
        r.HwName = hw.Name ?? "";
        r.SensorName = s.Name ?? "";
        r.Value = v;
        readings.Add(r);
      }
      foreach (IHardware sub in hw.SubHardware) CollectPower(sub, readings);
    }

    private void WriteStateSafe(bool ok, double temp, string source, double? power, string powerSource, string error)
    {
      try { WriteState(ok, temp, source, power, powerSource, error); } catch { }
    }

    private void WriteState(bool ok, double temp, string source, double? power, string powerSource, string error)
    {
      try { Directory.CreateDirectory(dataDir); } catch { }
      long ts = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
      StringBuilder sb = new StringBuilder();
      sb.Append("{\"ok\":").Append(ok ? "true" : "false");
      if (ok) sb.Append(",\"temp_c\":").Append(temp.ToString("0.0", CultureInfo.InvariantCulture));
      else sb.Append(",\"temp_c\":null");
      sb.Append(",\"source\":\"").Append(Escape(source)).Append("\"");
      if (ok && power.HasValue) sb.Append(",\"power_w\":").Append(power.Value.ToString("0.0", CultureInfo.InvariantCulture));
      else sb.Append(",\"power_w\":null");
      sb.Append(",\"power_source\":\"").Append(Escape(powerSource)).Append("\"");
      sb.Append(",\"ts\":").Append(ts.ToString(CultureInfo.InvariantCulture));
      sb.Append(",\"error\":\"").Append(Escape(error)).Append("\"}");
      string tmp = outFile + ".tmp";
      File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
      try {
        if (File.Exists(outFile)) {
          try { File.Replace(tmp, outFile, null); }
          catch { File.Copy(tmp, outFile, true); try { File.Delete(tmp); } catch { } }
        } else {
          File.Move(tmp, outFile);
        }
      } catch {
        try { File.WriteAllText(outFile, sb.ToString(), new UTF8Encoding(false)); } catch { }
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
      }
    }

    private static string Escape(string s)
    {
      if (string.IsNullOrEmpty(s)) return "";
      StringBuilder sb = new StringBuilder();
      foreach (char c in s) {
        if (c == '\\' || c == '"') sb.Append('\\').Append(c);
        else if (c == '\n') sb.Append("\\n");
        else if (c == '\r') sb.Append("\\r");
        else if (c == '\t') sb.Append("\\t");
        else if (c < ' ') sb.Append(' ');
        else sb.Append(c);
      }
      return sb.ToString();
    }

    private void Log(string msg)
    {
      try {
        if (!Directory.Exists(dataDir)) Directory.CreateDirectory(dataDir);
        if (logBytes == 0) {
          try { if (File.Exists(logFile)) logBytes = (int)new FileInfo(logFile).Length; } catch { }
        }
        if (logBytes > 512 * 1024) {
          try { File.Delete(logFile); } catch { }
          logBytes = 0;
        }
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + msg + "\r\n";
        File.AppendAllText(logFile, line, Encoding.UTF8);
        logBytes += line.Length;
      } catch { }
    }

    public static void Main(string[] args)
    {
      if (args.Length > 0 && string.Equals(args[0], "--console", StringComparison.OrdinalIgnoreCase)) {
        CpuTempService svc = new CpuTempService();
        svc.StartWorker();
        Console.WriteLine("StrataCpuTemp console mode, output: " + svc.OutFile);
        Thread.Sleep(3500);
        svc.StopWorker();
        try { Console.WriteLine(File.Exists(svc.OutFile) ? File.ReadAllText(svc.OutFile) : "no output file"); }
        catch (Exception ex) { Console.WriteLine("read failed: " + ex.Message); }
        return;
      }
      ServiceBase.Run(new CpuTempService());
    }
  }
}

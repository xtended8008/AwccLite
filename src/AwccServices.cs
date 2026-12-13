// Pause / resume Alienware Command Center.
//
// Every AWCC process (AWCC.*SubAgent, AWPerformance.*SubAgent -> OCControl.Service, AlienFXSubAgent,
// Alienware.Purchased.Apps.Systray) is started by the Dell TechHub service (DellTechHub,
// Dell.TechHub.exe), so stopping that service stops AWCC. It's set to Disabled while paused so it
// doesn't come back at reboot or when another Dell tool starts it; resuming sets it back to Automatic.
// Side effect: TechHub also hosts SupportAssist / Dell Update agents, which pause too.
using System;
using System.Diagnostics;
using System.ServiceProcess;

namespace AwLite
{
    public static class AwccServices
    {
        public const string ServiceName = "DellTechHub";

        static readonly string[] Leftovers =
        {
            "OCControl.Service", "AWCC.SCSubAgent", "AWCC.UCSubAgent", "AWPerformance.SCSubAgent",
            "AWPerformance.UCSubAgent", "AlienFXSubAgent", "Alienware.Purchased.Apps.Systray", "AWCC",
        };

        public static bool Exists()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName)) { var s = sc.Status; return true; }
            }
            catch { return false; }
        }

        /// <summary>"running (Automatic)", "stopped (Disabled)", or "not installed".</summary>
        public static string Status()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                    return sc.Status.ToString().ToLowerInvariant() + " (" + StartType() + ")";
            }
            catch { return "not installed"; }
        }

        public static bool IsPaused()
        {
            try
            {
                using (var sc = new ServiceController(ServiceName))
                    return sc.Status == ServiceControllerStatus.Stopped && StartType() == "Disabled";
            }
            catch { return false; }
        }

        static string StartType()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\" + ServiceName))
                {
                    object v = key == null ? null : key.GetValue("Start");
                    switch (v == null ? -1 : Convert.ToInt32(v))
                    {
                        case 2: return "Automatic";
                        case 3: return "Manual";
                        case 4: return "Disabled";
                        default: return "unknown";
                    }
                }
            }
            catch { return "unknown"; }
        }

        /// <summary>Stop AWCC: disable + stop DellTechHub, then end any AWCC process left over.</summary>
        public static bool Pause(out string message)
        {
            string output;
            if (Sc("config " + ServiceName + " start= disabled", out output) != 0)
            {
                message = "Couldn't disable " + ServiceName + ": " + output.Trim();
                return false;
            }
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                    }
                }
            }
            catch (Exception ex)
            {
                message = "Couldn't stop " + ServiceName + ": " + ex.Message;
                return false;
            }

            int killed = 0;
            foreach (string name in Leftovers)
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(5000); killed++; } catch { }
                    p.Dispose();
                }
            message = "AWCC paused (" + ServiceName + " stopped and disabled"
                    + (killed > 0 ? ", " + killed + " leftover process(es) ended" : "") + ").";
            return true;
        }

        /// <summary>Start AWCC again: DellTechHub back to Automatic and started.</summary>
        public static bool Resume(out string message)
        {
            string output;
            if (Sc("config " + ServiceName + " start= auto", out output) != 0)
            {
                message = "Couldn't re-enable " + ServiceName + ": " + output.Trim();
                return false;
            }
            try
            {
                using (var sc = new ServiceController(ServiceName))
                {
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
                    }
                }
            }
            catch (Exception ex)
            {
                message = "Re-enabled, but couldn't start " + ServiceName + ": " + ex.Message;
                return false;
            }
            message = "AWCC resumed (" + ServiceName + " running, Automatic).";
            return true;
        }

        static int Sc(string args, out string output)
        {
            var psi = new ProcessStartInfo("sc.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            var err = new System.Text.StringBuilder();
            using (Process p = Process.Start(psi))
            {
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) err.AppendLine(e.Data);
                };
                p.BeginErrorReadLine();
                string stdout = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                output = stdout + err.ToString();
                return p.ExitCode;
            }
        }
    }
}

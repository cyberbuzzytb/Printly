using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Printly;

internal static class FirewallSetup
{
    private const int PrivateProfile = 2;
    private const int Inbound = 1;
    private const int Allow = 1;
    private const int Tcp = 6;
    private const int Udp = 17;

    public static bool HasRequiredRules(string programPath, int port)
    {
        try
        {
            var firewallType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (firewallType is null) return false;
            object policyObject = Activator.CreateInstance(firewallType)!;
            dynamic policy = policyObject;
            object rulesObject = policy.Rules;
            bool ipp = false, mdns = false;
            foreach (object item in (IEnumerable)rulesObject)
            {
                dynamic rule = item;
                string name = Convert.ToString(rule.Name) ?? "";
                if (!ipp) ipp = Matches(rule, programPath, port, Tcp);
                if (!mdns) mdns = Matches(rule, programPath, 5353, Udp);
                if (ipp && mdns) break;
            }
            Marshal.FinalReleaseComObject(rulesObject);
            Marshal.FinalReleaseComObject(policyObject);
            return ipp && mdns;
        }
        catch
        {
            return false;
        }
    }

    public static string? FindInstallerScript()
    {
        DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; directory is not null && i < 8; i++, directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "install-firewall.ps1");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public static Process? StartElevatedInstaller(string scriptPath, string programPath, int port)
    {
        string arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ProgramPath \"{programPath}\" -Port {port}";
        return Process.Start(new ProcessStartInfo("powershell.exe", arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static bool Matches(dynamic rule, string programPath, int localPort, int protocol)
    {
        if (!(bool)rule.Enabled || (int)rule.Direction != Inbound || (int)rule.Action != Allow || (int)rule.Protocol != protocol)
            return false;

        int profiles = (int)rule.Profiles;
        if (profiles != 0 && (profiles & PrivateProfile) == 0) return false;

        string application = Convert.ToString(rule.ApplicationName) ?? "";
        if (!Path.GetFullPath(application).Equals(Path.GetFullPath(programPath), StringComparison.OrdinalIgnoreCase)) return false;

        string ports = Convert.ToString(rule.LocalPorts) ?? "";
        if (!ports.Split(',').Any(port => port.Trim() == localPort.ToString(System.Globalization.CultureInfo.InvariantCulture))) return false;

        string remotes = Convert.ToString(rule.RemoteAddresses) ?? "";
        return remotes.Contains("LocalSubnet", StringComparison.OrdinalIgnoreCase);
    }
}

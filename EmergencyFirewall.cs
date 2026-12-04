using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    static class EmergencyFirewall
    {
        sealed class Request
        {
            public Request() { }
            public string Address, SubnetMask, HelperPath;
            public int Port;
        }

        internal static void RequestPermission()
        {
            try
            {
                var settings = EmergencyController.Store.Read();
                if (!settings.Enabled) { MessageBox.Show("먼저 새 휴대폰 연결 버튼으로 QR을 만들어 줘."); return; }
                var request = new Request { Address = settings.Address, SubnetMask = settings.SubnetMask, Port = settings.Port, HelperPath = Path.Combine(EmergencyController.Store.Root, "emergency-control.exe") };
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(request)));
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--enable-emergency-firewall " + encoded) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show("Wi-Fi 연결 허용을 취소했어.", "휴대폰 비상정지"); }
        }

        internal static void Enable(string encoded)
        {
            try
            {
                var principal = new WindowsPrincipal(WindowsIdentity.GetCurrent());
                if (!principal.IsInRole(WindowsBuiltInRole.Administrator)) throw new InvalidOperationException("관리자 승인이 필요해.");
                var request = new JavaScriptSerializer().Deserialize<Request>(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
                bool local = request != null && request.Port == 28643 && PhoneNetwork.Private(System.Net.IPAddress.Parse(request.Address))
                    && NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                        .Any(address => address.Address.ToString() == request.Address && address.IPv4Mask.ToString() == request.SubnetMask);
                if (!local) throw new InvalidOperationException("PC의 Wi-Fi 주소가 바뀌었어. QR을 다시 만들어 줘.");
                string helper = Path.GetFullPath(request.HelperPath);
                if (!File.Exists(helper) || Path.GetFileName(helper) != "emergency-control.exe" || Updates.Hash(helper) != Updates.Hash(Application.ExecutablePath))
                    throw new InvalidOperationException("비상정지 프로세스 파일을 확인하지 못했어. QR을 다시 만들어 줘.");
                string ruleName = "ScreenGuard.Emergency.LAN." + PhoneAuthentication.Hash(helper.ToUpperInvariant()).Replace('/', '_').Replace('+', '-');
                var settings = new EmergencySettings { Address = request.Address, SubnetMask = request.SubnetMask, Port = request.Port };
                dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2"));
                dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule"));
                try
                {
                    rule.Name = ruleName;
                    rule.Description = "Screen Guard 휴대폰 비상정지 · 같은 Wi-Fi 대역만 허용";
                    rule.ApplicationName = helper;
                    rule.Protocol = 6;
                    rule.LocalPorts = settings.Port.ToString();
                    rule.LocalAddresses = settings.Address;
                    rule.RemoteAddresses = PhoneNetwork.Subnet(settings);
                    rule.Direction = 1;
                    rule.Action = 1;
                    rule.Profiles = Int32.MaxValue;
                    rule.EdgeTraversal = false;
                    rule.Enabled = true;
                    dynamic previous = null;
                    foreach (dynamic existing in policy.Rules)
                    {
                        if (existing.Name != ruleName) continue;
                        previous = existing;
                        policy.Rules.Remove(ruleName);
                        break;
                    }
                    try { policy.Rules.Add(rule); }
                    catch { if (previous != null) policy.Rules.Add(previous); throw; }
                }
                finally { Marshal.FinalReleaseComObject(rule); Marshal.FinalReleaseComObject(policy); }
                MessageBox.Show("같은 Wi-Fi 대역의 휴대폰 연결을 허용했어.\n휴대폰 앱에서 QR을 스캔해 줘.", "휴대폰 비상정지");
            }
            catch (Exception error)
            {
                MessageBox.Show(error is InvalidOperationException ? error.Message : "Wi-Fi 연결을 허용하지 못했어. 관리자 권한과 PC의 네트워크 정책을 확인해 줘.", "휴대폰 비상정지");
                Environment.ExitCode = 1;
            }
        }
    }
}

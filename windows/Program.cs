using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace StoreApp
{
    /// <summary>Signature of the Zebra CoreScanner BarcodeEvent (dispid 3).</summary>
    public delegate void ZebraBarcodeHandler(short eventType, ref string pscanData);

    static class Brand
    {
#if STORE_SHAM
        public const string Title = "شام للاتصالات - Sham Telecom";
        public const string DataFolder = "ShamTelecom";
#else
        public const string Title = "Wael Telecom - وائل تيليكوم";
        public const string DataFolder = "WaelTelecom";
#endif
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    class MainForm : Form
    {
        const string Host = "app.example";
        readonly WebView2 web;
        static readonly Color Bg = Color.FromArgb(11, 19, 16);

        public MainForm()
        {
            Text = Brand.Title;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(1200, 860);
            MinimumSize = new Size(420, 600);
            BackColor = Bg;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Bg };
            Controls.Add(web);
            Load += async (s, e) => await InitAsync();
        }

        async Task InitAsync()
        {
            try
            {
                // Data lives in %LOCALAPPDATA%\<Store>\WebView2 – separate per store, survives app updates.
                string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Brand.DataFolder, "WebView2");
                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                await web.EnsureCoreWebView2Async(env);
                var core = web.CoreWebView2;

                string appDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app");
                core.SetVirtualHostNameToFolderMapping(Host, appDir, CoreWebView2HostResourceAccessKind.Allow);

                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = true;

                // allow the webcam without asking every time
                core.PermissionRequested += (s, e) =>
                {
                    if (e.PermissionKind == CoreWebView2PermissionKind.Camera)
                        e.State = CoreWebView2PermissionState.Allow;
                };

                // external links open in the normal browser
                core.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    try { Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
                };
                core.NavigationStarting += (s, e) =>
                {
                    if (!e.Uri.StartsWith("https://" + Host + "/") && !e.Uri.StartsWith("about:") && !e.Uri.StartsWith("data:"))
                    {
                        e.Cancel = true;
                        try { Process.Start(new ProcessStartInfo(e.Uri) { UseShellExecute = true }); } catch { }
                    }
                };

                // once the page has loaded, connect to a Unitech/Zebra scanner that is in SNAPI mode (if the Zebra driver is installed)
                core.NavigationCompleted += (s, e) =>
                {
                    if (zebraStarted) { SendSnapiStatus(); return; }
                    zebraStarted = true;
                    StartZebra();
                };

                web.Source = new Uri("https://" + Host + "/index.html");
            }
            catch (WebView2RuntimeNotFoundException)
            {
                var r = MessageBox.Show(
                    "This app needs Microsoft Edge WebView2 Runtime (free, from Microsoft).\n\nOpen the download page now?",
                    Brand.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (r == DialogResult.Yes)
                    try { Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true }); } catch { }
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not start the app:\n" + ex.Message, Brand.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        }

        // ================= Zebra CoreScanner (SNAPI mode) =================
        // The Unitech MS852 (Zebra engine) can be in "SNAPI" mode, where it does not type like a keyboard.
        // If Zebra's free CoreScanner driver is installed we receive scans from it directly, so the gun
        // works in BOTH keyboard mode and SNAPI mode without re-configuring it.
        object zebra;
        ZebraBarcodeHandler zebraHandler; // keep a reference so it is not garbage-collected
        bool zebraStarted;
        string snapiStatus = "none";

        void StartZebra()
        {
            try
            {
                Type t = Type.GetTypeFromProgID("CoreScanner.CoreScanner");
                if (t != null)
                {
                    zebra = Activator.CreateInstance(t);
                    var openArgs = new object[] { 0, new short[] { 1 }, (short)1, 0 };   // 1 = all scanner types
                    var openMods = new[] { new ParameterModifier(4) };
                    openMods[0][3] = true;
                    zebra.GetType().InvokeMember("Open", BindingFlags.InvokeMethod, null, zebra, openArgs, openMods, null, null);

                    zebraHandler = OnZebraBarcode;
                    ComEventsHelper.Combine(zebra, new Guid("981E3D8B-C756-4195-A702-F198965031C6"), 3, zebraHandler);
                    ZebraExec(1001, "<inArgs><cmdArgs><arg-int>1</arg-int><arg-int>1</arg-int></cmdArgs></inArgs>"); // register for barcode events
                    snapiStatus = "driver";
                }
            }
            catch { snapiStatus = "driver-error"; }

            if (snapiStatus != "driver")
            {
                // no driver: tell the user if a scanner is plugged in SNAPI mode
                Task.Run(() =>
                {
                    bool snapi = false;
                    try
                    {
                        using (var q = new ManagementObjectSearcher("SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%SNAPI%'"))
                            snapi = q.Get().Count > 0;
                    }
                    catch { }
                    if (snapi) snapiStatus = "no-driver";
                    BeginInvoke((Action)SendSnapiStatus);
                });
            }
            else SendSnapiStatus();
        }

        int ZebraExec(int opcode, string inXml)
        {
            var args = new object[] { opcode, inXml, "", 0 };
            var mods = new[] { new ParameterModifier(4) };
            mods[0][2] = true;
            mods[0][3] = true;
            zebra.GetType().InvokeMember("ExecCommand", BindingFlags.InvokeMethod, null, zebra, args, mods, null, null);
            return args[3] is int st ? st : -1;
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

        void OnZebraBarcode(short eventType, ref string pscanData)
        {
            string code = DecodeScanData(pscanData);
            if (string.IsNullOrEmpty(code)) return;
            Action send = () =>
            {
                // Other programs (e.g. the Syriatel app) get the same scans from the Zebra driver.
                // Only react when THIS window is the one in front, so scanning an ID / SIM for Syriatel is ignored here.
                if (GetForegroundWindow() != Handle || WindowState == FormWindowState.Minimized) return;
                SendJs("window.__gunScan && window.__gunScan(" + JsStr(code) + ")");
            };
            if (InvokeRequired) BeginInvoke(send); else send();
        }

        /// <summary>CoreScanner sends the barcode as hex bytes: &lt;datalabel&gt;0x36 0x32 ...&lt;/datalabel&gt;</summary>
        static string DecodeScanData(string xml)
        {
            if (string.IsNullOrEmpty(xml)) return null;
            var m = Regex.Match(xml, "<datalabel>(.*?)</datalabel>", RegexOptions.Singleline);
            if (!m.Success) return null;
            var bytes = new System.Collections.Generic.List<byte>();
            foreach (Match h in Regex.Matches(m.Groups[1].Value, "0x([0-9A-Fa-f]{1,2})"))
                bytes.Add(Convert.ToByte(h.Groups[1].Value, 16));
            return Encoding.UTF8.GetString(bytes.ToArray()).Trim('\r', '\n', '\t', ' ', '\0');
        }

        void SendSnapiStatus() => SendJs("window.__snapiStatus && window.__snapiStatus(" + JsStr(snapiStatus) + ")");

        void SendJs(string js)
        {
            try { web.CoreWebView2?.ExecuteScriptAsync(js); } catch { }
        }

        static string JsStr(string v)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in v)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 32 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}

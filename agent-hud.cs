// hdr-toggle.cs — Agent HUD（HDR 开关 + DeepSeek 余额 + GLM 订阅用量悬浮侧边栏）
// 用系统自带 csc.exe (.NET Framework 4.x, 仅支持 C#5 语法) 编译，见 build.ps1；Win10/11 零依赖运行
// 用法:
//   agent-hud.exe              启动侧边栏（单实例，带托盘图标）
//   agent-hud.exe -state       打印 HDR 状态（退出码 0=ON 1=OFF 2=错误）
//   agent-hud.exe -toggle      切换一次（退出码=切换后状态: 0=ON 1=OFF 2=错误）
//   agent-hud.exe -on / -off   强制开/关（退出码 0=成功 2=失败）
//   agent-hud.exe -quit        退出（托盘+侧边栏）（0=已关闭 1=未找到）
//   agent-hud.exe -settings    启动并打开设置页（调试/高级用法）
//   agent-hud.exe -popup:ds|zc 启动并固定展开对应抽屉（布局调试用）
// 交互: 图标悬停时在角色下方原位滑出额度抽屉（DeepSeek=纯余额，ZCode=双圈套数字），
//       离开延迟消失，点击固定、再点收回；HDR 钮双击确认（单击进入「确认?」琥珀态，3 秒内再点才切换，超时自动还原）防误触；
//       HDR 圆钮点击切换 HDR；窗口可拖动，拖近屏幕边缘吸附半隐藏；托盘左键显示/隐藏，
//       右键菜单：设置/数据配置/退出；侧边栏右键菜单同
// 数据: ZCode 用量 = {zcode_base}/api/monitor/usage/quota/limit，认证用本机 ZCode 凭证
//       (~/.zcode/v2/credentials.json 的 oauth:bigmodel:access_token，enc:v1 = AES-256-GCM,
//        key=sha256("zcode-credential-fallback:win32:{profile}:{user}")，BCrypt P/Invoke 解密)
//       unit=3,number=5 → 五小时圈；unit=6,number=1 → 本周圈
//       DeepSeek 余额 = {deepseek_base}/user/balance，Bearer key（agent-hud.ini 里 deepseek_key）
// 配置: agent-hud.ini（exe 旁），设置页可视化编辑；开机自启写 HKCU Run 注册表

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using SA = System.Windows.Automation;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SD = System.Drawing;
using WF = System.Windows.Forms;
using Ellipse = System.Windows.Shapes.Ellipse;

[assembly: AssemblyTitle("Agent HUD")]
[assembly: AssemblyProduct("Agent HUD")]
[assembly: AssemblyDescription("Agent HUD：HDR 开关 + DeepSeek 余额 + GLM 订阅用量悬浮侧边栏")]
[assembly: AssemblyCompany("Agent HUD Project")]
[assembly: AssemblyCopyright("Copyright (C) 2026 Agent HUD Project")]
[assembly: AssemblyVersion("2.9.35.0")]
[assembly: AssemblyFileVersion("2.9.35.0")]

namespace AgentHud
{
    // ---------- HDR CCD API（勿改判定逻辑） ----------
    public static class HdrCtl
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct LUID { public uint LowPart; public int HighPart; }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusAndFlags;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx;
            public uint technology; public uint rotation; public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate; public uint scanLineOrdering;
            public uint targetAvailable; public uint statusAndFlags;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_DEVICE_INFO_HEADER { public uint type; public uint size; public LUID adapterId; public uint id; }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value; public uint colorEncoding; public uint bitsPerPixelFormat;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_SDR_WHITE_LEVEL
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint SDRWhiteLevel;
        }
        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value;
        }

        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out int pc, out int mc);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref int pc, [In, Out] DISPLAYCONFIG_PATH_INFO[] paths, ref int mc, IntPtr modes, IntPtr topo);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO req);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL req);
        [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE req);

        private static bool FindPrimary(out DISPLAYCONFIG_PATH_INFO primary)
        {
            primary = new DISPLAYCONFIG_PATH_INFO();
            int pc, mc;
            // 注意: QDC_DATABASE_CURRENT(2) 不能与其他 QDC_* 组合，否则返回 87
            if (GetDisplayConfigBufferSizes(2, out pc, out mc) != 0) return false;
            DISPLAYCONFIG_PATH_INFO[] paths = new DISPLAYCONFIG_PATH_INFO[pc];
            IntPtr buf = Marshal.AllocHGlobal(mc * 64);
            try
            {
                int pn = pc, mn = mc;
                if (QueryDisplayConfig(2, ref pn, paths, ref mn, buf, IntPtr.Zero) != 0) return false;
                for (int i = 0; i < pn; i++)
                {
                    if ((paths[i].sourceInfo.statusAndFlags & 0x1) != 0) { primary = paths[i]; return true; }
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // 返回: -2 无主显 path, -1 API 调用失败, 1 HDR 关, 2 HDR 开
        // 本机(雷神 P275MS PLUS @240Hz)驱动 quirk: 开=0x3(enabled+supported)；关=0x1——
        // enabled 位切关后滞留为 1 不清零，单独不可信。0x1 时用 SDR 白电平仲裁:
        // HDR 关时恒为 1000，开时随「SDR 内容亮度」抬高。唯一误判窗口: HDR 开且滑块拉到最低。
        public static int GetHdrState()
        {
            DISPLAYCONFIG_PATH_INFO p;
            if (!FindPrimary(out p)) return -2;
            DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
            info.header.type = 9;   // DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO（不是 12！）
            info.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO));
            info.header.adapterId = p.targetInfo.adapterId;
            info.header.id = p.targetInfo.id;
            if (DisplayConfigGetDeviceInfo(ref info) != 0) return -1;
            int v = (int)info.value;
            if ((v & 0x3) == 0x3) return 2;
            if ((v & 0x1) != 0) return SdrWhiteOf(ref p) > 1000 ? 2 : 1;   // 复用已查到的 path，不二次 QueryDisplayConfig
            return 1;
        }

        // SDR 白电平（1/1000 × 80nit；HDR 关=1000，开=随 SDR 内容亮度抬高）
        public static int GetSdrWhite()
        {
            DISPLAYCONFIG_PATH_INFO p;
            if (!FindPrimary(out p)) return -2;
            return SdrWhiteOf(ref p);
        }

        private static int SdrWhiteOf(ref DISPLAYCONFIG_PATH_INFO p)
        {
            DISPLAYCONFIG_SDR_WHITE_LEVEL info = new DISPLAYCONFIG_SDR_WHITE_LEVEL();
            info.header.type = 11;  // DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL
            info.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SDR_WHITE_LEVEL));
            info.header.adapterId = p.targetInfo.adapterId;
            info.header.id = p.targetInfo.id;
            if (DisplayConfigGetDeviceInfo(ref info) != 0) return -1;
            return (int)info.SDRWhiteLevel;
        }

        // 返回 0 = 成功
        public static int SetHdr(bool enable)
        {
            DISPLAYCONFIG_PATH_INFO p;
            if (!FindPrimary(out p)) return -2;
            DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE pkt = new DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE();
            pkt.header.type = 10;   // DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE（不是 13！）
            pkt.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE));
            pkt.header.adapterId = p.targetInfo.adapterId;
            pkt.header.id = p.targetInfo.id;
            pkt.value = enable ? 1u : 0u;
            return DisplayConfigSetDeviceInfo(ref pkt);
        }

        // 返回切换后的实测状态: 1(关) / 2(开)，失败或异常返回原状态码
        public static int ToggleHdr()
        {
            int s = GetHdrState();
            if (s == 2) return SetHdr(false) == 0 ? GetHdrState() : s;
            if (s == 1) return SetHdr(true) == 0 ? GetHdrState() : s;
            return s;
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lp);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wp, IntPtr lp);

        // 关闭正在运行的实例（标题 HDR Toggle 的可见窗口发 WM_CLOSE）
        public static bool CloseRunningWidget()
        {
            // 不筛可见性：窗口可能处于托盘隐藏状态，也要能被 -quit 关掉
            bool found = false;
            EnumWindows(delegate(IntPtr h, IntPtr lp)
            {
                StringBuilder sb = new StringBuilder(256);
                GetWindowText(h, sb, 256);
                if (sb.ToString() == "Agent HUD" || sb.ToString() == "HDR Toggle")   // 兼容改名前的旧实例
                { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); found = true; return false; }
                return true;
            }, IntPtr.Zero);
            return found;
        }
    }

    // ---------- ZCode 凭证解密（enc:v1 = AES-256-GCM，key=sha256(secret)，经 CNG BCrypt） ----------
    public static class ZcodeCred
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct AUTH_INFO
        {
            // 注意：真实内存布局 cbSize 在前、dwInfoVersion 在后（MSDN 文档写反了，按文档写会 0xC000000D）
            public int cbSize; public uint dwInfoVersion;
            public IntPtr pbNonce; public int cbNonce;
            public IntPtr pbAuthData; public int cbAuthData;
            public IntPtr pbTag; public int cbTag;
            public IntPtr pbMacContext; public int cbMacContext;
            public int cbAAD; public long cbData;
            public uint dwFlags;
        }
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] private static extern int BCryptOpenAlgorithmProvider(out IntPtr hAlg, string alg, string impl, uint flags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] private static extern int BCryptSetProperty(IntPtr hObj, string prop, byte[] val, int size, uint flags);
        [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)] private static extern int BCryptGetProperty(IntPtr hObj, string prop, byte[] val, int size, out int result, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptGenerateSymmetricKey(IntPtr hAlg, out IntPtr hKey, IntPtr pbKeyObject, int cbKeyObject, byte[] secret, int cbSecret, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptDestroyKey(IntPtr hKey);
        [DllImport("bcrypt.dll")] private static extern int BCryptCloseAlgorithmProvider(IntPtr hAlg, uint flags);
        [DllImport("bcrypt.dll")] private static extern int BCryptDecrypt(IntPtr hKey, byte[] pbInput, int cbInput, ref AUTH_INFO pPaddingInfo, IntPtr pbIV, int cbIV, byte[] pbOutput, int cbOutput, out int pcbResult, uint flags);

        // 与 zcode 桌面端一致：env ZCODE_CREDENTIAL_SECRET 优先，否则回退串
        private static string Secret()
        {
            string e = Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET");
            if (!string.IsNullOrEmpty(e)) return e;
            return "zcode-credential-fallback:win32:" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + ":" + Environment.UserName;
        }

        public static string Decrypt(string enc)
        {
            return Decrypt(enc, null);
        }

        public static string Decrypt(string enc, string credPath)
        {
            if (enc.StartsWith("enc:v2:")) return DecryptV2(enc, credPath);
            if (!enc.StartsWith("enc:v1:")) return enc;
            string[] parts = enc.Substring(7).Split('.');
            if (parts.Length != 3) throw new Exception("密文格式非法");
            byte[] iv = FromB64Url(parts[0]), tag = FromB64Url(parts[1]), ct = FromB64Url(parts[2]);
            if (iv.Length != 12 || tag.Length != 16) throw new Exception("IV/AuthTag 长度非法");
            byte[] key = SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(Secret()));
            return GcmDecrypt(key, iv, tag, ct);
        }

        // v2:os:<keyid>:<iv.tag.ct>（ZCode 桌面端 2026-11 起的托管加密）：AES-256-GCM 密文格式与 v1 相同，
        // 密钥改存 Windows 凭据管理器——条目名 = hex(sha256(凭据文件绝对路径)) + ".ZCode Credential Encryption"，
        // blob = UTF-16LE 的 base64url(32B 密钥)；keyid = sha256(密钥)[0..12] hex，仅作标识不参与解密。
        private static string DecryptV2(string enc, string credPath)
        {
            string rest = enc.Substring(7);   // "os:<keyid>:<iv.tag.ct>"
            int c1 = rest.IndexOf(':');
            int c2 = c1 < 0 ? -1 : rest.IndexOf(':', c1 + 1);
            if (c1 != 2 || c2 < 0) throw new Exception("v2 密文格式非法（仅支持 os 托管）");
            string[] parts = rest.Substring(c2 + 1).Split('.');
            if (parts.Length != 3) throw new Exception("v2 密文格式非法");
            byte[] iv = FromB64Url(parts[0]), tag = FromB64Url(parts[1]), ct = FromB64Url(parts[2]);
            if (iv.Length != 12 || tag.Length != 16) throw new Exception("IV/AuthTag 长度非法");
            return GcmDecrypt(ManagedKey(credPath), iv, tag, ct);
        }

        // 读凭据管理器里的托管密钥（ZCode keyring：service="ZCode Credential Encryption"）
        private static byte[] ManagedKey(string credPath)
        {
            string rel = string.IsNullOrEmpty(credPath)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".zcode", "v2", "credentials.json")
                : credPath;
            string full = Path.GetFullPath(rel);
            byte[] hb = SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(full));
            StringBuilder sb = new StringBuilder(hb.Length * 2);
            foreach (byte b in hb) sb.Append(b.ToString("x2"));
            string target = sb.ToString() + ".ZCode Credential Encryption";
            IntPtr p;
            if (!CredReadW(target, 1, 0, out p)) throw new Exception("托管密钥不在凭据管理器（先在 ZCode 桌面端登录一次）");
            try
            {
                MANAGED_CRED c = (MANAGED_CRED)Marshal.PtrToStructure(p, typeof(MANAGED_CRED));
                byte[] blob = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, blob, 0, blob.Length);
                byte[] key = FromB64Url(Encoding.Unicode.GetString(blob));
                if (key.Length != 32) throw new Exception("托管密钥长度非法");
                return key;
            }
            finally { CredFree(p); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MANAGED_CRED
        {
            public int Flags; public int Type; public string TargetName; public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize; public IntPtr CredentialBlob; public int Persist;
            public int AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName;
        }
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredReadW(string target, int type, int flags, out IntPtr credPtr);
        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr cred2);

        // AES-256-GCM（BCrypt）：v1/v2 共用解密主体
        private static string GcmDecrypt(byte[] key, byte[] iv, byte[] tag, byte[] ct)
        {
            IntPtr hAlg, hKey;
            if (BCryptOpenAlgorithmProvider(out hAlg, "AES", null, 0) != 0) throw new Exception("BCryptOpen 失败");
            try
            {
                byte[] gcmVal = Encoding.Unicode.GetBytes("ChainingModeGCM\0");   // 必须 UTF-16 且带空终止符
                if (BCryptSetProperty(hAlg, "ChainingMode", gcmVal, gcmVal.Length, 0) != 0) throw new Exception("设 GCM 失败");
                // 官方示例要求按 ObjectLength 分配 key object（传 NULL 会在解密时报 0xC000000D）
                byte[] lenBuf = new byte[4]; int gotLen;
                if (BCryptGetProperty(hAlg, "ObjectLength", lenBuf, 4, out gotLen, 0) != 0) throw new Exception("取 ObjectLength 失败");
                int objLen = BitConverter.ToInt32(lenBuf, 0);
                IntPtr keyObj = objLen > 0 && objLen < 0x10000 ? Marshal.AllocHGlobal(objLen) : IntPtr.Zero;
                try
                {
                    if (BCryptGenerateSymmetricKey(hAlg, out hKey, keyObj, objLen, key, key.Length, 0) != 0) throw new Exception("导 key 失败");
                    try
                    {
                        IntPtr pn = Marshal.AllocHGlobal(iv.Length);
                        IntPtr pt = Marshal.AllocHGlobal(tag.Length);
                        Marshal.Copy(iv, 0, pn, iv.Length);
                        Marshal.Copy(tag, 0, pt, tag.Length);
                        AUTH_INFO ai = new AUTH_INFO();
                        ai.cbSize = Marshal.SizeOf(typeof(AUTH_INFO)); ai.dwInfoVersion = 1;
                        ai.pbNonce = pn; ai.cbNonce = iv.Length;
                        ai.pbTag = pt; ai.cbTag = tag.Length;
                        try
                        {
                            byte[] ob = new byte[ct.Length]; int got;
                            int st = BCryptDecrypt(hKey, ct, ct.Length, ref ai, IntPtr.Zero, 0, ob, ob.Length, out got, 0);
                            if (st != 0) throw new Exception("解密失败 status=0x" + st.ToString("X"));
                            return Encoding.UTF8.GetString(ob, 0, got);
                        }
                        finally { Marshal.FreeHGlobal(pn); Marshal.FreeHGlobal(pt); }
                    }
                    finally { BCryptDestroyKey(hKey); }
                }
                finally { if (keyObj != IntPtr.Zero) Marshal.FreeHGlobal(keyObj); }
            }
            finally { BCryptCloseAlgorithmProvider(hAlg, 0); }
        }

        private static byte[] FromB64Url(string s)
        {
            string b = s.Replace('-', '+').Replace('_', '/');
            while (b.Length % 4 != 0) b += "=";
            return Convert.FromBase64String(b);
        }
    }

    // ---------- v2.1 改名迁移：pos / ini / 自启注册表 旧名 -> 新名 ----------
    internal static class LegacyMigrator
    {
        public static void Run()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                MigrateFile(Path.Combine(dir, "hdr-toggle.pos"), Path.Combine(dir, "agent-hud.pos"));
                MigrateFile(Path.Combine(dir, "hdr-sidebar.ini"), Path.Combine(dir, "agent-hud.ini"));
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    object oldV = k.GetValue("HDR Toggle");
                    object newV = k.GetValue("Agent HUD");
                    if (oldV is string && newV == null)
                    {
                        // 仅当新值不存在时才沿用旧路径（避免覆盖用户在设置里写入的新值）
                        string p = ((string)oldV).Trim('"');
                        if (File.Exists(p)) k.SetValue("Agent HUD", "\"" + p + "\"");
                    }
                    if (oldV != null) k.DeleteValue("HDR Toggle", false);
                }
            }
            catch { }
        }

        private static void MigrateFile(string oldPath, string newPath)
        {
            try
            {
                if (File.Exists(oldPath) && !File.Exists(newPath)) File.Copy(oldPath, newPath);
            }
            catch { }
        }
    }

    // ---------- DeepSeek key：Windows 凭据管理器存储（ini 不落密钥） ----------
    public static class SecretStore
    {
        private const string Target = "AgentHUD/DeepSeekKey";
        private const string BigModelTarget = "AgentHUD/BigModelKey";

        public static string GetBigModel()
        {
            IntPtr p;
            if (!CredReadW(BigModelTarget, CRED_TYPE_GENERIC, 0, out p)) return "";
            try
            {
                CREDENTIAL c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                byte[] blob = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, blob, 0, blob.Length);
                return Encoding.Unicode.GetString(blob);
            }
            finally { CredFree(p); }
        }

        public static void SetBigModel(string key)
        {
            byte[] blob = string.IsNullOrEmpty(key) ? new byte[0] : Encoding.Unicode.GetBytes(key);
            IntPtr pBlob = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
            try
            {
                Marshal.Copy(blob.Length == 0 ? new byte[1] : blob, 0, pBlob, blob.Length);
                CREDENTIAL c = new CREDENTIAL();
                c.Flags = 0; c.Type = CRED_TYPE_GENERIC;
                c.TargetName = BigModelTarget;
                c.Comment = "Agent HUD BigModel API key";
                c.CredentialBlobSize = blob.Length;
                c.CredentialBlob = pBlob;
                c.Persist = CRED_PERSIST_LOCAL_MACHINE;
                c.AttributeCount = 0; c.Attributes = IntPtr.Zero;
                c.TargetAlias = null;
                c.UserName = Environment.UserName;
                if (!CredWriteW(ref c, 0)) throw new Exception("CredWrite 失败");
            }
            finally { Marshal.FreeHGlobal(pBlob); }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWriteW(ref CREDENTIAL cred, int flags);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredReadW(string target, int type, int flags, out IntPtr credPtr);

        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr cred);

        private const int CRED_TYPE_GENERIC = 1;
        private const int CRED_PERSIST_LOCAL_MACHINE = 2;

        public static string Get()
        {
            IntPtr p;
            if (!CredReadW(Target, CRED_TYPE_GENERIC, 0, out p)) return "";
            try
            {
                CREDENTIAL c = (CREDENTIAL)Marshal.PtrToStructure(p, typeof(CREDENTIAL));
                byte[] blob = new byte[c.CredentialBlobSize];
                Marshal.Copy(c.CredentialBlob, blob, 0, blob.Length);
                return Encoding.Unicode.GetString(blob);
            }
            finally { CredFree(p); }
        }

        public static void Set(string key)
        {
            byte[] blob = string.IsNullOrEmpty(key) ? new byte[0] : Encoding.Unicode.GetBytes(key);
            IntPtr pBlob = Marshal.AllocHGlobal(Math.Max(1, blob.Length));
            try
            {
                Marshal.Copy(blob.Length == 0 ? new byte[1] : blob, 0, pBlob, blob.Length);
                CREDENTIAL c = new CREDENTIAL();
                c.Flags = 0; c.Type = CRED_TYPE_GENERIC;
                c.TargetName = Target;
                c.Comment = "Agent HUD DeepSeek API key";
                c.CredentialBlobSize = blob.Length;
                c.CredentialBlob = pBlob;
                c.Persist = CRED_PERSIST_LOCAL_MACHINE;
                c.AttributeCount = 0; c.Attributes = IntPtr.Zero;
                c.TargetAlias = null;
                c.UserName = Environment.UserName;
                if (!CredWriteW(ref c, 0)) throw new Exception("CredWrite 失败");
            }
            finally { Marshal.FreeHGlobal(pBlob); }
        }
    }

    // ---------- 配置（agent-hud.ini） ----------
    public static class SettingsData
    {
        public static string ExeDir { get { return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location); } }
        public static string IniPath { get { return Path.Combine(ExeDir, "agent-hud.ini"); } }

        public static Dictionary<string, string> Defaults()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            d["deepseek_key"] = "";
            d["bigmodel_key"] = "";
            d["deepseek_base"] = "https://api.deepseek.com";
            d["zcode_base"] = "";                    // 空=自动（按凭证 family 选 bigmodel/z.ai）
            d["zcode_credentials"] = "";             // 空=默认 ~/.zcode/v2/credentials.json
            d["refresh_minutes"] = "5";
            d["warn_low"] = "20";                    // 剩余 <20% 红
            d["warn_mid"] = "50";                    // 剩余 <50% 黄
            d["hover_details"] = "true";             // 悬停弹出详情
            d["show_tray"] = "true";                 // 托盘图标
            d["zc_mood_source"] = "five";            // GLM 表情驱动：five=5小时 / week=周 / worst=取最差
            d["show_ds"] = "true";                   // 显示 DeepSeek 角色
            d["show_zc"] = "true";                   // 显示 GLM 角色
            d["launch_zcode"] = "";                  // 双击 GLM 角色启动的程序
            d["launch_dsh"] = "";                    // 双击 DeepSeek 角色启动的程序
            d["fullscreen_action"] = "hide";         // 前台全屏程序时：hide=隐藏 / tuck=缩边 / none=不动
            d["dock_action"] = "hide";               // 贴边时：hide=半隐藏露12px / pin=仅吸附保持完整显示
            d["orientation"] = "vertical";           // 布局方向：vertical / horizontal / auto（贴上下横、贴左右竖）
            d["skin"] = "dark";                      // 面板材质：dark=黑 / glass=玻璃 / blur=毛玻璃
            d["blur_tint"] = "C8141E26";             // （仅旧系统生效）毛玻璃 Accent 色调
            d["bubble_dir"] = "auto";                // 气泡弹出方向：auto / right / left
            d["watch_toasts"] = "true";              // 接管 DSH/ZCode 的系统通知 → 角色气泡
            d["voice_on"] = "true";                  // 气泡人声提示音（大肥鱼/狐狸娘）
            d["voice_volume"] = "80";                // 人声音量 0-100
            d["blur_veil"] = "30";                   // 毛玻璃蒙版浓度（十六进制 alpha，越小越透）
            d["ds_warn"] = "20";                     // DeepSeek 余额 <X 元 → 紧张
            d["ds_daze"] = "1";                      // DeepSeek 余额 ≤Y 元 → 痴呆
            return d;
        }

        public static Dictionary<string, string> Load()
        {
            Dictionary<string, string> d = Defaults();
            try
            {
                if (File.Exists(IniPath))
                {
                    foreach (string raw in File.ReadAllLines(IniPath))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1).Trim().Trim('"');
                        if (d.ContainsKey(k)) d[k] = v;
                    }
                }
            }
            catch { }
            // 双击启动路径兜底：launch_zcode 未配置时探测 ZCode 桌面端安装目录
            try
            {
                if (d["launch_zcode"].Length == 0)
                {
                    string zdir = Environment.GetEnvironmentVariable("ZCODE_WINDOWS_APP_INSTALL_DIR");
                    string zexe = zdir == null ? "" : Path.Combine(zdir, "ZCode.exe");
                    if (zexe.Length > 0 && File.Exists(zexe)) d["launch_zcode"] = zexe;
                }
            }
            catch { }

            // DeepSeek key 从凭据管理器读取；旧版 ini 明文 key 自动迁移并从文件移除
            try
            {
                string key = SecretStore.Get();
                if (key.Length == 0 && d["deepseek_key"].Length > 0)
                {
                    SecretStore.Set(d["deepseek_key"]);
                    key = d["deepseek_key"];
                    try
                    {
                        if (File.Exists(IniPath))
                        {
                            var kept = new List<string>();
                            foreach (string raw in File.ReadAllLines(IniPath))
                                if (!raw.TrimStart().StartsWith("deepseek_key=")) kept.Add(raw);
                            File.WriteAllLines(IniPath, kept);
                        }
                    }
                    catch { }
                }
                d["deepseek_key"] = key;
            }
            catch { }
            // BigModel API Key（GLM 额度官方查询用）从凭据管理器读取
            try { d["bigmodel_key"] = SecretStore.GetBigModel(); } catch { }
            // 皮肤迁移：旧值统一映射到 黑色毛玻璃
            if (d["skin"] != "blur-dark" && d["skin"] != "blur-light" && d["skin"] != "dock") d["skin"] = "blur-dark";
            return d;
        }

        public static void Save(Dictionary<string, string> d)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# Agent HUD 配置（可在设置页修改，或手动编辑）");
            sb.AppendLine("# DeepSeek API key 存放在 Windows 凭据管理器（设置页可修改），不落本文件");
            sb.AppendLine("deepseek_base=" + d["deepseek_base"]);
            sb.AppendLine("# ZCode 接口地址：留空自动（按本机 ZCode 凭证选择 bigmodel.cn / z.ai）");
            sb.AppendLine("zcode_base=" + d["zcode_base"]);
            sb.AppendLine("# 数据刷新间隔（分钟）");
            sb.AppendLine("refresh_minutes=" + d["refresh_minutes"]);
            sb.AppendLine("# 额度变色阈值（剩余百分比）：低于 warn_low 红，低于 warn_mid 黄");
            sb.AppendLine("warn_low=" + d["warn_low"]);
            sb.AppendLine("warn_mid=" + d["warn_mid"]);
            sb.AppendLine("# 悬停图标弹出详情面板");
            sb.AppendLine("hover_details=" + d["hover_details"]);
            sb.AppendLine("# 显示托盘图标");
            sb.AppendLine("show_tray=" + d["show_tray"]);
            sb.AppendLine("# GLM 角色表情由哪个额度驱动：five=5小时 / week=本周 / worst=取更差的一个");
            sb.AppendLine("zc_mood_source=" + d["zc_mood_source"]);
            sb.AppendLine("# 显示哪些角色（只看一个或都不要都可以）");
            sb.AppendLine("show_ds=" + d["show_ds"]);
            sb.AppendLine("show_zc=" + d["show_zc"]);
            sb.AppendLine("# 双击角色启动的程序（GLM 角色双击启动 zcode / DeepSeek 角色双击启动 dsh）");
            sb.AppendLine("launch_zcode=" + d["launch_zcode"]);
            sb.AppendLine("launch_dsh=" + d["launch_dsh"]);
            sb.AppendLine("fullscreen_action=" + d["fullscreen_action"]);
            sb.AppendLine("dock_action=" + d["dock_action"]);
            sb.AppendLine("orientation=" + d["orientation"]);
            sb.AppendLine("skin=" + d["skin"]);
            sb.AppendLine("blur_tint=" + d["blur_tint"]);
            sb.AppendLine("blur_veil=" + d["blur_veil"]);
            sb.AppendLine("# 气泡弹出方向：auto（按吸附边自动）/ right / left");
            sb.AppendLine("bubble_dir=" + d["bubble_dir"]);
            sb.AppendLine("# 接管 DSH/ZCode 桌面端的系统通知 → 角色气泡（关掉后只剩 HUD 自身通道）");
            sb.AppendLine("watch_toasts=" + d["watch_toasts"]);
            sb.AppendLine("voice_on=" + d["voice_on"]);
            sb.AppendLine("voice_volume=" + d["voice_volume"]);
            sb.AppendLine("# DeepSeek 余额分档（元）：低于 ds_warn 紧张，低于等于 ds_daze 痴呆");
            sb.AppendLine("ds_warn=" + d["ds_warn"]);
            sb.AppendLine("ds_daze=" + d["ds_daze"]);
            File.WriteAllText(IniPath, sb.ToString(), Encoding.UTF8);
        }

        public static bool Flag(Dictionary<string, string> d, string key)
        {
            string v = d[key].Trim().ToLowerInvariant();
            return v != "false" && v != "0" && v != "off" && v != "no";
        }

        public static double Num(Dictionary<string, string> d, string key, double fallback)
        {
            double v;
            return double.TryParse(d[key], out v) ? v : fallback;
        }

        // ---------- 开机自启（HKCU Run） ----------
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "Agent HUD";

        public static bool GetAutostart()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    return k != null && k.GetValue(RunValue) != null;
                }
            }
            catch { return false; }
        }

        public static void SetAutostart(bool on)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (k == null) return;
                    if (on)
                    {
                        string exe = Path.Combine(ExeDir, "agent-hud.exe");
                        if (!File.Exists(exe)) return;   // 目标不存在就不写，避免残留死路径
                        k.SetValue(RunValue, "\"" + exe + "\"");
                    }
                    else if (k.GetValue(RunValue) != null) k.DeleteValue(RunValue);
                }
            }
            catch { }
        }
    }

    // ---------- 数据源：DeepSeek 余额 + ZCode 订阅用量 ----------
    public class DsInfo
    {
        public bool Ok; public string Balance; public string Currency; public string Granted; public string Error;
    }
    public class LimitInfo
    {
        public double RemainFrac = -1;   // 剩余比例 0~1；-1=未知
        public double Used, Total;
        public DateTime ResetAt = DateTime.MinValue;
    }
    public class ZcInfo
    {
        public bool Ok; public LimitInfo Five = new LimitInfo(); public LimitInfo Week = new LimitInfo();
        public string Level = ""; public string Error;
        public string TokenTail = "";   // 调试输出只允许露末四位
    }

    public static class DataFeed
    {
        private static void SetTls()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }   // TLS 1.2
        }

        private static string HttpGet(string url, string bearer, int timeoutMs, out long httpStatus)
        {
            SetTls();
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.Headers[HttpRequestHeader.Authorization] = "Bearer " + bearer;
            req.Accept = "application/json";
            httpStatus = -1;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    httpStatus = (long)resp.StatusCode;
                    return sr.ReadToEnd();
                }
            }
            catch (WebException we)
            {
                HttpWebResponse er = we.Response as HttpWebResponse;
                if (er != null)
                {
                    httpStatus = (long)er.StatusCode;
                    using (StreamReader sr = new StreamReader(er.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
                }
                throw;
            }
        }

        private static IDictionary<string, object> JsonObj(JavaScriptSerializer js, string s)
        {
            return js.DeserializeObject(s) as IDictionary<string, object>;
        }
        private static double Num(object o)
        {
            if (o is int) return (int)o;
            if (o is long) return (long)o;
            if (o is double) return (double)o;
            if (o is decimal) return (double)(decimal)o;
            if (o is string) { double v; if (double.TryParse((string)o, out v)) return v; }
            return double.NaN;
        }
        private static object Get(IDictionary<string, object> d, string k)
        {
            object o; d.TryGetValue(k, out o); return o;
        }

        // ---------- DeepSeek ----------
        // GET /user/balance → 新版 {"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"..","granted_balance":"..","topped_up_balance":".."}]}
        //                    （旧版 balance_info 单对象，兼容解析）
        public static DsInfo FetchDeepSeek(string baseUrl, string key)
        {
            DsInfo r = new DsInfo();
            if (key == null) key = "";
            key = key.Trim();
            if (key.Length == 0) { r.Error = "未配置 API Key"; return r; }
            try
            {
                long st;
                string body = HttpGet(baseUrl.TrimEnd('/') + "/user/balance", key, 12000, out st);
                JavaScriptSerializer js = new JavaScriptSerializer();
                IDictionary<string, object> root = JsonObj(js, body);
                if (root == null) throw new Exception("响应不是 JSON（HTTP " + st + "）");
                if (st != 200)
                {
                    // 透传服务器错误：{"error":{"message":"..."}} 或 {"msg":"..."}
                    string msg = "";
                    object errO;
                    if (root.TryGetValue("error", out errO) && errO is IDictionary<string, object>)
                    {
                        object m;
                        if (((IDictionary<string, object>)errO).TryGetValue("message", out m) && m != null) msg = m.ToString();
                    }
                    if (msg.Length == 0) { object m2; if (root.TryGetValue("msg", out m2) && m2 != null) msg = m2.ToString(); }
                    if (msg.Length == 0) msg = body.Length > 120 ? body.Substring(0, 120) : body;
                    throw new Exception("HTTP " + st + (msg.Length > 0 ? "：" + msg : ""));
                }
                // 新版 balance_infos 数组（取第一条）；兼容旧版 balance_info 对象
                object bal;
                if (!root.TryGetValue("balance_infos", out bal) || !(bal is IEnumerable<object>))
                    root.TryGetValue("balance_info", out bal);
                if (bal is IEnumerable<object>)
                {
                    foreach (object it in (IEnumerable<object>)bal)
                    {
                        bal = it as IDictionary<string, object>;
                        if (bal != null) break;
                    }
                }
                if (!(bal is IDictionary<string, object>)) throw new Exception("响应里没有余额字段（HTTP " + st + "）");
                IDictionary<string, object> b = (IDictionary<string, object>)bal;
                object tb, gb, cur;
                b.TryGetValue("total_balance", out tb);
                b.TryGetValue("granted_balance", out gb);
                b.TryGetValue("currency", out cur);
                r.Balance = tb == null ? "?" : tb.ToString();
                r.Granted = gb == null ? "?" : gb.ToString();
                r.Currency = cur == null ? "CNY" : cur.ToString();
                r.Ok = true;
            }
            catch (Exception ex) { r.Error = MaskSecret(key, ex.Message); }
            return r;
        }

        // ---------- ZCode ----------
        private static string CredentialsPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".zcode", "v2", "credentials.json");
        }

        // 从本机 zcode 凭证取 access token：优先 bigmodel，其次 zai（返回 null 表示 family 未找到）
        private static string LoadAccessToken(string preferredFamily, out string family)
        {
            family = null;
            string path = CredentialsPath();
            if (!File.Exists(path)) throw new Exception("未找到 ZCode 凭证文件");
            JavaScriptSerializer js = new JavaScriptSerializer();
            IDictionary<string, object> root = JsonObj(js, File.ReadAllText(path));
            if (root == null) throw new Exception("凭证文件不是 JSON");
            string[] order = preferredFamily == "zai"
                ? new string[] { "oauth:zai:access_token", "oauth:bigmodel:access_token" }
                : new string[] { "oauth:bigmodel:access_token", "oauth:zai:access_token" };
            foreach (string k in order)
            {
                object v;
                if (root.TryGetValue(k, out v) && v is string)
                {
                    family = k.Contains("zai") ? "zai" : "bigmodel";
                    return ZcodeCred.Decrypt((string)v);
                }
            }
            throw new Exception("凭证里没有 oauth access_token（先在 ZCode 桌面端登录）");
        }

        // GET /api/monitor/usage/quota/limit → {code:200,data:{limits:[{unit,number,usage,currentValue,remaining,percentage,nextResetTime}],level}}
        public static ZcInfo FetchZcode(Dictionary<string, string> cfg)
        {
            ZcInfo r = new ZcInfo();
            string tokenTail = "****";
            try
            {
                string family;
                string token;
                // v2.9.24：官方 BigModel API Key 优先（bigmodel.cn 控制台创建，稳定不随 ZCode 桌面端更新失效）；
                // 未配置时回退 ZCode 本机凭据（跟随 ZCode 更新可能失效）
                string manualKey = "";
                try { manualKey = (cfg["bigmodel_key"] ?? "").Trim(); } catch { }
                if (manualKey.Length > 0)
                {
                    token = manualKey;
                    family = (cfg["zcode_base"] ?? "").Contains("z.ai") ? "zai" : "bigmodel";
                }
                else
                {
                    token = LoadAccessToken(null, out family);
                }
                string baseUrl = cfg["zcode_base"];
                if (string.IsNullOrEmpty(baseUrl))
                    baseUrl = family == "zai" ? "https://api.z.ai" : "https://open.bigmodel.cn";
                long st;
                string body = HttpGet(baseUrl.TrimEnd('/') + "/api/monitor/usage/quota/limit", token, 15000, out st);
                JavaScriptSerializer js = new JavaScriptSerializer();
                IDictionary<string, object> root = JsonObj(js, body);
                if (root == null) throw new Exception("响应不是 JSON");
                object codeO; root.TryGetValue("code", out codeO);
                if (Num(codeO) != 200) throw new Exception("code=" + (codeO == null ? "?" : codeO.ToString()));
                object dataO;
                if (!root.TryGetValue("data", out dataO) || !(dataO is IDictionary<string, object>)) throw new Exception("缺少 data");
                IDictionary<string, object> data = (IDictionary<string, object>)dataO;
                object lvl; data.TryGetValue("level", out lvl);
                r.Level = lvl == null ? "" : lvl.ToString();
                object limO;
                if (!data.TryGetValue("limits", out limO) || !(limO is IEnumerable<object>)) throw new Exception("缺少 limits");
                foreach (object item in (IEnumerable<object>)limO)
                {
                    IDictionary<string, object> m = item as IDictionary<string, object>;
                    if (m == null) continue;
                    double unit = Num(Get(m, "unit")), number = Num(Get(m, "number"));
                    double total = Num(Get(m, "usage")), used = Num(Get(m, "currentValue")), remain = Num(Get(m, "remaining"));
                    LimitInfo li = null;
                    if (unit == 3 && number == 5) li = r.Five;          // 5 小时窗
                    else if (unit == 6 && number == 1) li = r.Week;     // 1 周
                    if (li == null) continue;
                    li.Used = used; li.Total = total;
                    if (!double.IsNaN(remain) && total > 0) li.RemainFrac = Math.Max(0, Math.Min(1, remain / total));
                    object nr; m.TryGetValue("nextResetTime", out nr);
                    if (nr != null)
                    {
                        double ms = Num(nr);
                        if (!double.IsNaN(ms) && ms > 0) li.ResetAt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime();
                    }
                }
                if (r.Five.RemainFrac < 0 && r.Week.RemainFrac < 0) throw new Exception("limits 里没有 5h/周额度");
                r.Ok = true;
                tokenTail = token.Length > 4 ? token.Substring(token.Length - 4) : "****";
            }
            catch (Exception ex) { r.Error = MaskSecret(tokenTail, ex.Message); }
            finally { r.TokenTail = tokenTail; }
            return r;
        }

        // 脱敏：错误文本中若出现密钥/令牌，只保留末四位（调试输出红线）
        public static string MaskSecret(string secret, string text)
        {
            if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text)) return text;
            string key = secret.Trim();
            if (key.Length < 4) return text;
            string tail = key.Substring(key.Length - 4);
            return text.Replace(key, "****" + tail);
        }

        public static string CurrencySymbol(string c)
        {
            if (c == "CNY") return "¥";
            if (c == "USD") return "$";
            return c + " ";
        }

        // 额度→分档：0 充足 / 1 中等 / 2 见底（阈值可在设置页调）
        public static int MoodFromRemain(double frac, double low, double mid)
        {
            if (frac > mid) return 0;
            if (frac > low) return 1;
            return 2;
        }
    }

    // ---------- 小工具 ----------
    internal static class Ui
    {
        public static bool DebugLogEnabled;   // 仅 -pintest/-hovertest 调试命令开启

        public static SolidColorBrush Brush(byte a, byte r, byte g, byte b)
        {
            SolidColorBrush b2 = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            b2.Freeze();
            return b2;
        }
        public static Color Col(byte r, byte g, byte b) { return Color.FromRgb(r, g, b); }
        public static Color Col(byte a, byte r, byte g, byte b) { return Color.FromArgb(a, r, g, b); }

        // 圆环零件（进度弧 + 底环 + 中央数字）
        public class RingParts
        {
            public Grid Ring; public Ellipse Bg; public System.Windows.Shapes.Path Arc; public System.Windows.Shapes.Path ArcUnder; public TextBlock Num; public TextBlock NumMain;
            public double Size, Stroke;
        }
        public static RingParts MakeRing(double size, double stroke, double font)
        {
            RingParts p = new RingParts();
            p.Size = size; p.Stroke = stroke;
            p.Ring = new Grid { Width = size, Height = size };
            p.Bg = new Ellipse { Stroke = Ui.Brush(0x33, 0xFF, 0xFF, 0xFF), StrokeThickness = stroke, IsHitTestVisible = false };
            p.Arc = new System.Windows.Shapes.Path
            {
                StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };
            p.ArcUnder = new System.Windows.Shapes.Path
            {
                StrokeThickness = stroke + 1.6,   // 细黑边：彩色弧下面垫一圈更粗的黑弧
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            };
            p.Num = new TextBlock
            {
                FontSize = font,
                FontWeight = FontWeights.Bold,
                Foreground = Ui.Brush(0xF0, 0x10, 0x10, 0x10),   // 数字黑边：黑色副本垫底偏移 1px
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1, 1, 0, 0),
                IsHitTestVisible = false,
            };
            p.NumMain = new TextBlock
            {
                FontSize = font,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            p.Ring.Children.Add(p.Bg);
            p.Ring.Children.Add(p.ArcUnder);
            p.Ring.Children.Add(p.Arc);
            p.Ring.Children.Add(p.Num);
            p.Ring.Children.Add(p.NumMain);
            return p;
        }

        // frac<0 → 中性灰圈 "–"（v2.9.20：失败/无数据不再显示「?」报错脸，改用中性占位）
        public static void SetRing(RingParts p, double frac, Color color)
        {
            SolidColorBrush b = new SolidColorBrush(frac < 0 ? Ui.Col(0x99, 0x99, 0x99) : color);
            b.Freeze();
            SolidColorBrush edge = Ui.Brush(0xE6, 0x10, 0x10, 0x10);   // 细黑边
            p.Arc.Stroke = b;
            p.ArcUnder.Stroke = edge;
            p.Num.Foreground = frac >= 0 ? b : Ui.Brush(0xFF, 0x99, 0x99, 0x99);
            p.Num.Text = frac < 0 ? "–" : ((int)Math.Round(frac * 100)).ToString();
            p.NumMain.Text = p.Num.Text;
            p.NumMain.Foreground = frac >= 0 ? b : Ui.Brush(0xFF, 0x99, 0x99, 0x99);
            p.Bg.Stroke = Ui.Brush(0x33, 0xFF, 0xFF, 0xFF);
            if (frac < 0) { p.Arc.Data = null; return; }
            if (frac >= 0.995) { p.Arc.Data = null; p.Bg.Stroke = b; return; }   // 满圈直接画整圆
            double r = (p.Size - p.Stroke) / 2, c0 = p.Size / 2;
            double sweep = 360.0 * frac;
            double a1 = -Math.PI / 2 + sweep * Math.PI / 180.0;
            PathFigure fig = new PathFigure();
            fig.StartPoint = new Point(c0, c0 - r);
            ArcSegment seg = new ArcSegment();
            seg.Point = new Point(c0 + r * Math.Cos(a1), c0 + r * Math.Sin(a1));
            seg.Size = new Size(r, r);
            seg.IsLargeArc = sweep > 180;
            seg.SweepDirection = SweepDirection.Clockwise;
            fig.Segments.Add(seg);
            PathGeometry pg = new PathGeometry();
            pg.Figures.Add(fig);
            p.Arc.Data = pg;
        }

        public static ImageSource ResImage(string resName)
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName))
                {
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = s;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { return null; }
        }

        public static void OpenUrl(string url)
        {
            try { System.Diagnostics.Process.Start(url); } catch { }
        }
    }

    // ---------- 帧动画播放器：GIF / PNG 精灵图统一为「独立帧组 + 每帧延时」，按额度状态切表 ----------
    internal class FramePlayer
    {
        private const int FrameW = 96;   // 帧统一物化到 96×96（显示 74，余量留给高 DPI）
        private readonly Image _img = new Image();
        private readonly string _prefix, _fallbackRes;
        private BitmapSource[] _frames;   // 冻结的独立位图（不引用解码器——否则整张 GIF 的全尺寸解码帧常驻内存）
        private int[] _cum;               // 到第 i 帧结束的累计毫秒（严格递增，供二分）
        private int _loopMs, _cur = -1, _curStart, _curEnd, _loadSeq;
        private string _sheet;

        public FramePlayer(string prefix, double size, string fallbackRes)
        {
            _prefix = prefix; _fallbackRes = fallbackRes;
            _img.Width = size; _img.Height = size;
            _img.IsHitTestVisible = false;
            RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.LowQuality);   // 线性缩放省 CPU（74px 下与高质量肉眼无差）
            SetSheet("normal");
        }

        public Image Visual { get { return _img; } }

        // 切表：同表幂等；解码放线程池（GIF 上百帧解码 100-300ms，在 UI 线程做会让动画卡一下），完成后回 UI 线程换帧组
        public void SetSheet(string key)
        {
            if (_sheet == key) return;
            _sheet = key;
            int seq = ++_loadSeq;
            Dispatcher ui = Dispatcher.CurrentDispatcher;
            ThreadPool.QueueUserWorkItem(delegate
            {
                BitmapSource[] fr; int[] dl;
                if (!LoadSheet(key, out fr, out dl)) return;   // 素材全缺：保留旧帧组
                // 解码器及其全尺寸解码帧只靠终结器释放，且此刻才真正不可达（LoadSheet 已返回）——收一次，
                // 否则每切一次表就有一张 GIF 的 256² 全帧挂在私有内存里等下一次 Gen2
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                ui.BeginInvoke((Action)delegate
                {
                    if (seq != _loadSeq) return;   // 期间又切了表：本组作废
                    _frames = fr; _cur = -1;
                    _cum = new int[dl.Length];
                    for (int i = 0; i < dl.Length; i++) _cum[i] = (i > 0 ? _cum[i - 1] : 0) + dl[i];
                    _loopMs = _cum[dl.Length - 1];
                }, DispatcherPriority.Background);
            });
        }

        // 设置保存/素材更换后强制重载（无需重启）
        public void Reload() { string k = _sheet; _sheet = null; if (k != null) SetSheet(k); }

        // 按绝对时间推进（时基由 Widget 的秒表提供）。240Hz 回调里绝大多数落在当前帧时窗内 → O(1) 直返
        public void Advance(int elapsedMs)
        {
            if (_frames == null || _cum == null || _loopMs <= 0) return;
            int t = ((elapsedMs % _loopMs) + _loopMs) % _loopMs;
            if (_cur >= 0 && t >= _curStart && t < _curEnd) return;
            int i = Array.BinarySearch(_cum, t);
            if (i >= 0) i++; else i = ~i;   // 落在 [cum[i-1], cum[i]) 的帧；恰在边界上属于下一帧
            if (i >= _frames.Length) i = _frames.Length - 1;
            _cur = i; _curStart = i > 0 ? _cum[i - 1] : 0; _curEnd = _cum[i];
            _img.Source = _frames[i];
        }

        // 素材优先级：assets\anim-XX-<状态>.gif → 同名 PNG 精灵图 → 内嵌静态图标
        private bool LoadSheet(string key, out BitmapSource[] frames, out int[] delays)
        {
            frames = null; delays = null;
            try
            {
                List<BitmapSource> fl = new List<BitmapSource>();
                List<int> dl = new List<int>();
                string gif = Path.Combine(Assets.Dir(), _prefix + key + ".gif");
                if (File.Exists(gif))
                {
                    int refW = 0, refH = 0;
                    GifBitmapDecoder dec = new GifBitmapDecoder(new Uri(gif), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    foreach (BitmapFrame f in dec.Frames)
                    {
                        int ms = 60;
                        try
                        {
                            BitmapMetadata md = f.Metadata as BitmapMetadata;
                            if (md != null)
                            {
                                object d = md.GetQuery("/grctlext/Delay");   // 单位 1/100 秒
                                if (d != null) ms = Math.Max(20, Math.Min(500, Convert.ToInt32(d) * 10));
                            }
                        }
                        catch { }
                        // v2.9.31：部分帧防御——GIF 局部更新矩形帧（WPF 解码出小于首帧的尺寸）不作为新帧，
                        // 用上一帧补位该延时；否则局部区域被放大塞满整槽=角色周期性「突然变大」闪帧
                        if (fl.Count > 0 && (f.PixelWidth != refW || f.PixelHeight != refH)) { dl[dl.Count - 1] += ms; continue; }
                        refW = f.PixelWidth; refH = f.PixelHeight;
                        double sc = FrameW / (double)Math.Max(1, refW);
                        fl.Add(Materialize(new TransformedBitmap(f, new ScaleTransform(sc, sc))));
                        dl.Add(ms);
                    }
                }
                else
                {
                    // PNG 精灵图（≥2 格横排）或内嵌静态图标（单帧）。v2.9.35 修复：旧实现 _cache 从不填充，
                    // SetFrame 永远直返——GIF 缺失时兜底图标根本显示不出来
                    BitmapSource bmp = Assets.Load(_prefix + key + ".png", _fallbackRes);
                    if (bmp == null) return false;
                    int n = Math.Max(1, bmp.PixelWidth / FrameW);
                    for (int i = 0; i < n; i++)
                    {
                        BitmapSource cell = bmp;
                        if (n > 1) cell = new CroppedBitmap(bmp, new Int32Rect(i * FrameW, 0, FrameW, FrameW));
                        else if (bmp.PixelWidth != FrameW)
                        {
                            double sc = FrameW / (double)Math.Max(1, bmp.PixelWidth);
                            cell = new TransformedBitmap(bmp, new ScaleTransform(sc, sc));
                        }
                        fl.Add(Materialize(cell));
                        dl.Add(33);
                    }
                }
                if (fl.Count == 0) return false;
                frames = fl.ToArray(); delays = dl.ToArray();
                return true;
            }
            catch { return false; }
        }

        // 物化成独立 96px 位图：TransformedBitmap/CroppedBitmap 只是解码帧上的视图，会让整张 GIF 的
        // 256² 全尺寸帧常驻（上百帧 ≈ 26MB/表）；拷贝像素后解码器即可整体回收
        private static BitmapSource Materialize(BitmapSource src)
        {
            if (src.Format.BitsPerPixel != 32) src = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = src.PixelWidth, h = src.PixelHeight;
            byte[] buf = new byte[w * h * 4];
            src.CopyPixels(buf, w * 4, 0);
            BitmapSource bs = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
            bs.Freeze();
            return bs;
        }
    }

    internal static class Assets
    {
        public static string Dir()
        {
            return Path.Combine(SettingsData.ExeDir, "assets");
        }

        // 优先加载 assets 文件夹里的文件，缺失则回退内嵌资源（静态兜底）
        public static BitmapSource Load(string fileName, string embeddedFallback)
        {
            try
            {
                string p = Path.Combine(Dir(), fileName);
                if (File.Exists(p))
                {
                    BitmapImage bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(p);
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { }
            return string.IsNullOrEmpty(embeddedFallback) ? null : Ui.ResImage(embeddedFallback) as BitmapSource;
        }
    }

    public static class Program
    {
        internal static Mutex _mutex;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                // v2.9.27：Per-Monitor V2（清单 dpiAwareness 在 26300 未注册，改 API 声明；须在创建任何窗口前调用）
                // v2.9.35：v2.9.30 隔离测试时误改成 System Aware(-1) 未还原——多屏混合缩放会发虚且 WM_DPICHANGED 永不触发，恢复 PMv2
                try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
                // v2.9.30：软件渲染已实测回退——240Hz 屏上 WPF 软渲染循环本身常驻 8-16% CPU，得不偿失；
                // 呈现层异常由 ClipToBounds + 渲染看门狗兜底

                AppDomain.CurrentDomain.UnhandledException += delegate(object snd, UnhandledExceptionEventArgs ea)
                {
                    try { LogErr("APPDOMAIN", ea.ExceptionObject.ToString()); } catch { }
                };
                LegacyMigrator.Run();
                // 只把 -/ 开头的参数当 CLI 命令；其余杂散参数（如快捷方式残留）忽略，直接进 GUI
                string first = args.Length > 0 ? args[0] : "";
                if (first.StartsWith("-") || first.StartsWith("/"))
                {
                    string cmd = first.TrimStart('-', '/').ToLowerInvariant();
                    if (cmd == "popup:ds" || cmd == "popup:zc") return RunGui(false, cmd.Substring(6));
                    if (cmd == "settings") return RunGui(true, null);
                    if (cmd == "mockcycle") return RunGui(false, null, true);
                    if (cmd == "hover:ds" || cmd == "hover:zc") return RunGui(false, null, false, cmd.Substring(6));
                    if (cmd == "dbg") { Ui.DebugLogEnabled = true; return RunGui(false, null); }   // 正常 GUI + 调试日志（联调事件通道用）
                    if (cmd == "pintest") { Ui.DebugLogEnabled = true; return RunGui(false, null, false, null, true); }
                    if (cmd == "hovertest") { Ui.DebugLogEnabled = true; return RunGui(false, null, false, null, false, true); }
                    return RunCli(args);
                }
                return RunGui(false, null);
            }
            catch (Exception ex)
            {
                try { MessageBox(IntPtr.Zero, ex.ToString(), "Agent HUD", 0x10); } catch { }
                return 3;
            }
        }

        // 安装期自动配置：ZCode hooks 合并 + 双击启动路径探测（幂等，可重复调用）
        static string ProbeInstallLocation(string keyword, string exeName)
        {
            string[] hives = { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" };
            foreach (string hive in hives)
                foreach (Microsoft.Win32.RegistryKey root in new Microsoft.Win32.RegistryKey[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                {
                    try
                    {
                        using (Microsoft.Win32.RegistryKey k = root.OpenSubKey(hive))
                        {
                            if (k == null) continue;
                            foreach (string sk in k.GetSubKeyNames())
                            {
                                using (Microsoft.Win32.RegistryKey sub = k.OpenSubKey(sk))
                                {
                                    if (sub == null) continue;
                                    string name = sub.GetValue("DisplayName") as string;
                                    if (name == null || name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0) continue;
                                    string loc = sub.GetValue("InstallLocation") as string;
                                    if (string.IsNullOrEmpty(loc)) continue;
                                    string exe = Path.Combine(loc, exeName);
                                    if (File.Exists(exe)) return exe;
                                }
                            }
                        }
                    }
                    catch { }
                }
            return null;
        }

        static bool SerializeContainsCommand(object hooksObj, string exe)
        {
            try
            {
                var list = hooksObj as IEnumerable<object>;
                if (list == null) return false;
                foreach (object h in list)
                {
                    var d = h as IDictionary<string, object>;
                    if (d != null && d.ContainsKey("command") && ((string)d["command"]).IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch { }
            return false;
        }

        static int InstallHooks()
        {
            int rc = 0;
            // 1) ZCode hooks 合并（config.json 存在才做；没有 ZCode CLI 的用户跳过）
            try
            {
                string cfgPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".zcode", "cli", "config.json");
                if (File.Exists(cfgPath))
                {
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    var root = js.DeserializeObject(File.ReadAllText(cfgPath, Encoding.UTF8)) as IDictionary<string, object>;
                    if (root != null)
                    {
                        var hooks = root.ContainsKey("hooks") && root["hooks"] is IDictionary<string, object>
                            ? (IDictionary<string, object>)root["hooks"] : new Dictionary<string, object>();
                        if (!hooks.ContainsKey("enabled")) hooks["enabled"] = true;   // 已有设置不覆盖
                        var events = hooks.ContainsKey("events") && hooks["events"] is IDictionary<string, object>
                            ? (IDictionary<string, object>)hooks["events"] : new Dictionary<string, object>();
                        string exe = Assembly.GetExecutingAssembly().Location;
                        var stopHook = new Dictionary<string, object> { { "type", "process" }, { "command", exe },
                            { "args", new object[] { "-notify", "任务完成", "ZCode 会话已结束", "zcode" } }, { "timeoutMs", 15000 } };
                        var permHook = new Dictionary<string, object> { { "type", "process" }, { "command", exe },
                            { "args", new object[] { "-confirm", "--title", "权限请求", "--body", "ZCode 请求执行操作，请在 HUD 上选择", "--app", "zcode", "--timeout", "110", "--wait" } }, { "timeoutMs", 120000 } };
                        var permNotifyHook = new Dictionary<string, object> { { "type", "process" }, { "command", exe },
                            { "args", new object[] { "-notify", "待确认", "ZCode 有提问或计划待审批，HUD 无法代批，请回到 ZCode 窗口操作", "zcode" } }, { "timeoutMs", 15000 } };
                        // 追加而非覆盖：用户已有的同名事件 hook 保留
                        foreach (var pair in new[] { new KeyValuePair<string, object>("Stop", (object)stopHook) })
                        {
                            var list = events.ContainsKey(pair.Key) && events[pair.Key] is IEnumerable<object>
                                ? new List<object>(((IEnumerable<object>)events[pair.Key])) : new List<object>();
                            bool dup = false;
                            foreach (object entry in list)
                            {
                                var d = entry as IDictionary<string, object>;
                                if (d == null) continue;
                                if (d.ContainsKey("hooks") && SerializeContainsCommand(d["hooks"], exe)) { dup = true; break; }
                            }
                            if (!dup)
                            {
                                list.Add(new Dictionary<string, object> { { "hooks", new object[] { pair.Value } } });
                                events[pair.Key] = list.ToArray();
                            }
                        }
                        // v2.9.11：PermissionRequest 按工具名分流——AskUserQuestion（提问）→ 纯 notify，其余工具 → confirm
                        // 迁移：旧版安装的无 matcher 单条目（含本 exe）替换为分流双条目；已是新形态则幂等跳过
                        var prList = events.ContainsKey("PermissionRequest") && events["PermissionRequest"] is IEnumerable<object>
                            ? new List<object>(((IEnumerable<object>)events["PermissionRequest"])) : new List<object>();
                        bool hasNotifyMatcher = false, hasConfirmMatcher = false;
                        for (int i = prList.Count - 1; i >= 0; i--)
                        {
                            var d = prList[i] as IDictionary<string, object>;
                            if (d == null || !d.ContainsKey("hooks") || !SerializeContainsCommand(d["hooks"], exe)) continue;
                            string m = d.ContainsKey("matcher") ? (d["matcher"] + "") : null;
                            if (m == "^(AskUserQuestion|ExitPlanMode)$") { hasNotifyMatcher = true; continue; }
                            if (m == "^(?!(AskUserQuestion|ExitPlanMode)$).+$") { hasConfirmMatcher = true; continue; }
                            prList.RemoveAt(i);   // 旧版 matcher（含 v2.9.11 单问句版）→ 迁移替换
                        }
                        if (!hasNotifyMatcher)
                            prList.Add(new Dictionary<string, object> { { "matcher", "^(AskUserQuestion|ExitPlanMode)$" }, { "hooks", new object[] { permNotifyHook } } });
                        if (!hasConfirmMatcher)
                            prList.Add(new Dictionary<string, object> { { "matcher", "^(?!(AskUserQuestion|ExitPlanMode)$).+$" }, { "hooks", new object[] { permHook } } });
                        events["PermissionRequest"] = prList.ToArray();
                        hooks["events"] = events;
                        root["hooks"] = hooks;
                        File.WriteAllText(cfgPath, js.Serialize(root), new UTF8Encoding(false));   // 无 BOM：Node JSON.parse 不接受 BOM
                    }
                }
                else rc |= 1;
            }
            catch { rc |= 1; }
            // 2) 双击启动路径：ini 未填时按注册表探测（ZCode / DSH NEXT）
            try
            {
                var ini = SettingsData.Load();
                if (ini["launch_zcode"].Length == 0)
                {
                    string zc = ProbeInstallLocation("ZCode", "ZCode.exe");
                    if (zc != null) ini["launch_zcode"] = zc;
                }
                if (ini["launch_dsh"].Length == 0)
                {
                    string dsh = ProbeInstallLocation("DSH", "DSH NEXT.exe");
                    if (dsh != null) ini["launch_dsh"] = dsh;
                }
                SettingsData.Save(ini);
            }
            catch { rc |= 2; }
            return rc;
        }

        static int RunCli(string[] args)
        {
            AttachConsoleOut();
            string arg = args.Length > 0 ? args[0].TrimStart('-', '/').ToLowerInvariant() : "";

            // 通知：agent-hud.exe -notify "标题" "正文" [zcode|dsh]
            if (arg == "notify")
            {
                string title = args.Length > 1 ? args[1] : "通知";
                string body = args.Length > 2 ? args[2] : "";
                string app = args.Length > 3 ? args[3].ToLowerInvariant() : "zcode";
                string id = Guid.NewGuid().ToString("N");
                EventChannel.WriteRequest(id, app, "notify", title, body, null, 8);
                Out("NOTIFY_QUEUED " + id);
                return 0;
            }
            // 确认：agent-hud.exe -confirm --title T --body B [--app zcode] [--buttons 允许,拒绝] [--timeout 120] --wait
            // 阻塞等待 HUD 按钮结果；退出码：0=第一个按钮(允许) 1=第二个按钮(拒绝) 3=超时
            if (arg == "confirm")
            {
                string title = "权限请求", body = "", appId = "zcode", buttons = "允许,拒绝", id = Guid.NewGuid().ToString("N");
                int timeoutSec = 120; bool wait = false;
                for (int i = 1; i < args.Length; i++)
                {
                    string a = args[i].ToLowerInvariant();
                    string val = i + 1 < args.Length ? args[i + 1] : null;
                    if (a == "--title" && val != null) { title = args[i + 1]; i++; }
                    else if (a == "--body" && val != null) { body = args[i + 1]; i++; }
                    else if (a == "--app" && val != null) { appId = args[i + 1].ToLowerInvariant(); i++; }
                    else if (a == "--buttons" && val != null) { buttons = args[i + 1]; i++; }
                    else if (a == "--timeout" && val != null) { int.TryParse(args[i + 1], out timeoutSec); i++; }
                    else if (a == "--wait") { wait = true; }
                }
                string[] bl = buttons.Split(',');
                if (bl.Length < 2) bl = new string[] { "允许", "拒绝" };
                EventChannel.WriteRequest(id, appId, "confirm", title, body, bl, timeoutSec);
                Out("CONFIRM_QUEUED " + id);
                if (!wait) return 0;
                DateTime deadline = DateTime.Now.AddSeconds(Math.Max(5, timeoutSec) + 5);
                while (DateTime.Now < deadline)
                {
                    bool timeout;
                    string btn = EventChannel.ReadResponse(id, out timeout);
                    if (timeout) { Out("DECISION: timeout"); return 3; }
                    if (btn != null)
                    {
                        Out("DECISION: " + (btn == bl[0] ? "allow" : (btn == bl[1] ? "deny" : btn)));
                        return btn == bl[1] ? 2 : 0;
                    }
                    Thread.Sleep(150);
                }
                EventChannel.WriteResponse(id, null, true);
                Out("DECISION: timeout");
                return 3;
            }
            switch (arg)
            {
                case "state":
                    {
                        int s = HdrCtl.GetHdrState();
                        Out(StateText(s));
                        return s == 2 ? 0 : (s == 1 ? 1 : 2);
                    }
                case "toggle":
                    {
                        int s = HdrCtl.ToggleHdr();
                        Out(StateText(s));
                        return s == 2 ? 0 : (s == 1 ? 1 : 2);
                    }
                case "on":
                case "off":
                    {
                        int r = HdrCtl.SetHdr(arg == "on");
                        Out(r == 0 ? "OK" : "ERROR(" + r + ")");
                        return r == 0 ? 0 : 2;
                    }
                case "quit":
                    {
                        bool ok = HdrCtl.CloseRunningWidget();
                        Out(ok ? "QUIT_OK" : "QUIT_NONE");
                        return ok ? 0 : 1;
                    }
                case "install-hooks":
                    {
                        int rc = InstallHooks();
                        Out(rc == 0 ? "HOOKS_INSTALLED" : "HOOKS_PARTIAL(" + rc + ")");
                        return rc;
                    }
                case "debugdata":
                    {
                        // 红线：本命令只允许输出 成败/HTTP 码/数字；密钥令牌最多末四位
                        Dictionary<string, string> cfg = SettingsData.Load();
                        DsInfo ds = DataFeed.FetchDeepSeek(cfg["deepseek_base"], cfg["deepseek_key"]);
                        Out("DeepSeek: " + (ds.Ok ? "OK balance=" + ds.Balance + " " + ds.Currency + " granted=" + ds.Granted : "FAIL " + DataFeed.MaskSecret(cfg["deepseek_key"], ds.Error)));
                        ZcInfo zc = DataFeed.FetchZcode(cfg);
                        Out("ZCode: " + (zc.Ok
                            ? "OK level=" + zc.Level + " token=****" + zc.TokenTail + " 5h=" + zc.Five.RemainFrac.ToString("P0") + " (" + zc.Five.Used + "/" + zc.Five.Total + ") week=" + zc.Week.RemainFrac.ToString("P0") + " (" + zc.Week.Used + "/" + zc.Week.Total + ")"
                            : "FAIL " + DataFeed.MaskSecret(zc.TokenTail, zc.Error)));
                        return (ds.Ok && zc.Ok) ? 0 : 2;
                    }
                default:
                    Out("usage: agent-hud.exe [-state|-toggle|-on|-off|-quit|-debugdata|-settings|-popup:ds|-popup:zc|-mockcycle]");
            Out("       agent-hud.exe -notify \"title\" \"body\" [zcode|dsh]");
            Out("       agent-hud.exe -confirm --title T --body B [--app zcode] [--buttons A,B] [--timeout 120] [--wait]");
            Out("       agent-hud.exe -install-hooks  （安装器自动调用；合并 ZCode hooks + 探测启动路径）");
                    return 9;
            }
        }

        static string StateText(int s)
        {
            if (s == 2) return "ON";
            if (s == 1) return "OFF";
            if (s == -2) return "NO_PRIMARY_DISPLAY";
            return "ERROR(" + s + ")";
        }

        static void Out(string s) { try { Console.WriteLine(s); } catch { } }

        // winexe 默认无控制台：挂到父进程终端后重接 stdout，让 CLI 输出可见
        [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
        [DllImport("user32.dll")] private static extern int MessageBox(IntPtr hWnd, string text, string caption, int type);

        static void AttachConsoleOut()
        {
            try
            {
                if (AttachConsole(-1))
                {
                    StreamWriter w = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                    Console.SetOut(w);
                }
            }
            catch { }
        }

        static int RunGui(bool openSettings, string popupDebug, bool mockCycle = false, string hoverDebug = null, bool pinTest = false, bool hoverTest = false)
        {
            _mutex = new Mutex(false, "Local\\AgentHud");   // 单实例
            // 退出后快速重启的竞态：旧实例的互斥锁要等 Dispatcher 完全停止才释放。
            // 若拿锁即退（发信号给旧实例），旧实例可能随即死掉 -> 信号落空 -> 一个 HUD 都不剩（表现为"闪退"）。
            // 所以先等锁最多 3 秒：等到了就自己当主实例启动。
            bool owned = false;
            for (int i = 0; i < 30 && !owned; i++)
            {
                try { owned = _mutex.WaitOne(100); }
                catch (AbandonedMutexException) { owned = true; }
            }
            if (!owned)
            {
                // 已有实例在跑（窗口可能被藏了）：发信号让老实例把窗口亮出来
                EventWaitHandle show;
                if (EventWaitHandle.TryOpenExisting("Local\\AgentHudShow", out show))
                {
                    try { show.Set(); } catch { } finally { show.Dispose(); }
                }
                return 0;
            }
            EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\AgentHudShow");
            Widget w = new Widget(showEvent);
            _widget = w;
            w.MockCycle = mockCycle;
            // 开机自启/自愈重启/部署重启撞上全屏应用：先建句柄判一次，铺满就不 Show（否则 HUD 在游戏画面上闪 1 秒才让位）
            if (!w.HideIfFullscreenAtStartup()) w.Show();
            if (hoverDebug != null) w.DebugHover(hoverDebug);
            if (pinTest) w.DebugPinTest();
            if (hoverTest) w.DebugHoverTest();
            if (openSettings) w.OpenSettings();
            if (popupDebug != null) w.DebugPopup(popupDebug);
            w.Start();          // v1.3 起漏掉过这行：轮询/数据刷新定时器全靠它
            Dispatcher.CurrentDispatcher.UnhandledException += OnDispatcherException;
            Dispatcher.Run();   // 无 Application 对象，手动泵消息；Widget.Closed 里 BeginInvokeShutdown
            return 0;
        }

        private static Widget _widget;
        private static int _uceCount;
        private static DateTime _uceWindowStart = DateTime.MinValue;

        // v2.9.35 异常策略：单次异常不再终结进程（crash.log 实录 UCEERR_RENDERTHREADFAILURE 在 WM_WINDOWPOSCHANGED
        // 内击穿进程，看门狗来不及救）。渲染通道死亡（HRESULT 0x8898xxxx）60 秒内连出 5 次才自愈重启；其余记日志继续跑
        private static void OnDispatcherException(object snd, DispatcherUnhandledExceptionEventArgs ea)
        {
            bool renderDead = false;
            for (Exception ex = ea.Exception; ex != null; ex = ex.InnerException)
            {
                COMException ce = ex as COMException;
                if (ce != null && ((uint)ce.ErrorCode >> 16) == 0x8898) { renderDead = true; break; }
            }
            LogErr("DISPATCHER" + (renderDead ? "/RENDER" : ""), ea.Exception.ToString());
            if (renderDead)
            {
                DateTime now = DateTime.Now;
                if ((now - _uceWindowStart).TotalSeconds > 60) { _uceWindowStart = now; _uceCount = 0; }
                if (++_uceCount >= 5 && _widget != null) { _uceCount = 0; _widget.RestartSelf("RENDER-CHANNEL-DEAD"); }
            }
            ea.Handled = true;
        }

        private static DateTime _lastLogAt = DateTime.MinValue;
        private static int _logSuppressed;

        // crash.log 追加：限速 5 条/秒（渲染通道死亡时每帧都抛）+ 128KB 封顶后重写，日志永不撑爆磁盘
        internal static void LogErr(string tag, string text)
        {
            try
            {
                DateTime now = DateTime.Now;
                if ((now - _lastLogAt).TotalMilliseconds < 200) { _logSuppressed++; return; }
                _lastLogAt = now;
                string p = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "crash.log");
                FileInfo fi = new FileInfo(p);
                if (fi.Exists && fi.Length > 128 * 1024) File.WriteAllText(p, "");
                File.AppendAllText(p, now + " " + tag + (_logSuppressed > 0 ? "（同类 +" + _logSuppressed + " 条已合并）" : "") + "\r\n" + text + "\r\n", Encoding.UTF8);
                _logSuppressed = 0;
            }
            catch { }
        }
    }

    // ---------- 设置窗口（固定尺寸 + 页签：通用/数据源/关于） ----------
    public class SettingsWindow : Window
    {
        private readonly Widget _host;
        private readonly Dictionary<string, string> _cfg;
        private readonly Dictionary<string, string> _initialCfg;
        private CheckBox _chkAutostart, _chkTray, _chkHover, _chkShowKey, _chkShowDs, _chkShowZc, _chkWatchToasts, _chkVoice;
        private Slider _sldVoice;
        private ComboBox _cmbRefresh, _cmbLow, _cmbMid, _cmbMoodSrc, _cmbFs, _cmbSkin, _cmbBlurTint, _cmbBubbleDir, _cmbDsWarn, _cmbDsDaze, _cmbDock, _cmbOrient;
        private PasswordBox _pwdKey, _pwdBm;
        private TextBox _txtKey, _txtBm, _txtDsBase, _txtZcBase, _txtLaunchZc, _txtLaunchDs;
        private CheckBox _chkShowBm;
        private TextBlock _testResult;
        private bool _saved;
        private readonly List<Border> _tabBtns = new List<Border>();
        private readonly List<StackPanel> _tabPages = new List<StackPanel>();

        public SettingsWindow(Widget host)
        {
            _host = host;
            _cfg = host.CurrentConfig;
            _initialCfg = new Dictionary<string, string>(_cfg);
            Title = "Agent HUD · 设置";
            Width = 560; Height = 580;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;                    // 侧边栏本身 topmost，设置页跟它平级才不会被盖住
            Background = Ui.Brush(0xFF, 0x1A, 0x1C, 0x20);
            Icon = TryIcon();
            UseLayoutRounding = true;          // v2.9.18：像素对齐，小字号高 DPI 不发虚
            SnapsToDevicePixels = true;
            SourceInitialized += delegate
            {
                try { DwmBackdrop.Apply(new System.Windows.Interop.WindowInteropHelper(this).Handle, false, true); } catch { }
            };

            Grid root = new Grid { Margin = new Thickness(12) };
            RowDefinition r0 = new RowDefinition(); r0.Height = GridLength.Auto;
            RowDefinition r1 = new RowDefinition(); r1.Height = new GridLength(1, GridUnitType.Star);
            RowDefinition r2 = new RowDefinition(); r2.Height = GridLength.Auto;
            RowDefinition r3 = new RowDefinition(); r3.Height = GridLength.Auto;
            root.RowDefinitions.Add(r0); root.RowDefinitions.Add(r1);
            root.RowDefinitions.Add(r2); root.RowDefinitions.Add(r3);
            Content = root;

            // ---- 页签栏 ----
            StackPanel bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 0) };
            Grid.SetRow(bar, 0);
            root.Children.Add(bar);

            // ---- 页签内容区 ----
            Border contentBox = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Ui.Brush(0xFF, 0x1E, 0x20, 0x26),
                BorderBrush = Ui.Brush(0x24, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
            };
            Grid.SetRow(contentBox, 1);
            ScrollViewer scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Padding = new Thickness(4, 0, 6, 0),
            };
            Grid pages = new Grid();
            scroll.Content = pages;
            contentBox.Child = scroll;
            root.Children.Add(contentBox);

            // ===== 页签 0：通用 =====
            StackPanel p0 = new StackPanel { Margin = new Thickness(12), Visibility = Visibility.Visible };
            pages.Children.Add(p0); _tabPages.Add(p0);
            AddTab(bar, "通用", 0);
            // v2.9.18 卡片式分组：每卡一个主题，行=左标签右控件
            StackPanel cBubble = AddCard(p0, "气泡与提示音");
            _chkWatchToasts = AddSwitch(cBubble, "接管 DSH/ZCode 系统通知", SettingsData.Flag(_cfg, "watch_toasts"));
            _chkVoice = AddSwitch(cBubble, "气泡人声提示音（大肥鱼/狐狸娘）", SettingsData.Flag(_cfg, "voice_on"));
            _sldVoice = AddSlider(cBubble, "提示音音量", 0, 100, SettingsData.Num(_cfg, "voice_volume", 80));
            _sldVoice.ValueChanged += delegate { LivePreview(); };

            StackPanel cRole = AddCard(p0, "角色与额度");
            _chkShowDs = AddSwitch(cRole, "显示 DeepSeek 角色（大肥鱼）", SettingsData.Flag(_cfg, "show_ds"));
            _chkShowZc = AddSwitch(cRole, "显示 GLM 角色（订阅额度）", SettingsData.Flag(_cfg, "show_zc"));
            _cmbMoodSrc = AddCombo(cRole, "GLM 表情驱动", new string[] { "five", "week", "worst" }, _cfg["zc_mood_source"], null, "five=5小时额度（推荐） / week=本周 / worst=取更差");
            AddThresholds(cRole, _cfg["warn_low"], _cfg["warn_mid"]);
            _cmbDsWarn = AddCombo(cRole, "DeepSeek「紧张」阈值", new string[] { "10", "20", "30", "50" }, _cfg["ds_warn"], null, "余额低于此元数时角色变紧张");
            _cmbDsDaze = AddCombo(cRole, "DeepSeek「痴呆」阈值", new string[] { "0.5", "1", "2", "5" }, _cfg["ds_daze"], null, "余额低于等于此元数时角色变痴呆");

            StackPanel cLook = AddCard(p0, "外观");
            _cmbSkin = AddCombo(cLook, "皮肤", new string[] { "黑色毛玻璃", "白色毛玻璃", "macOS Dock" }, SkinLabel(_cfg["skin"]), null, null);
            _cmbBlurTint = AddCombo(cLook, "毛玻璃蒙版浓度", new string[] { "清透", "标准", "深邃" }, VeilLabel(_cfg["blur_veil"]), null, null);
            _cmbBubbleDir = AddCombo(cLook, "气泡弹出方向", new string[] { "自动", "永远向右", "永远向左" }, DirLabel(_cfg["bubble_dir"]), null, null);

            StackPanel cWin = AddCard(p0, "窗口行为");
            _cmbFs = AddCombo(cWin, "全屏时行为", new string[] { "自动隐藏", "缩边显示", "保持显示" }, FsLabel(_cfg["fullscreen_action"]), null, "前台有游戏/全屏视频时");
            _cmbDock = AddCombo(cWin, "贴边行为", new string[] { "吸附隐藏", "仅吸附" }, DockActLabel(_cfg["dock_action"]), null, "吸附隐藏=露 12px 边条；仅吸附=贴边保持完整显示");
            _cmbOrient = AddCombo(cWin, "布局方向", new string[] { "竖向", "横向", "自动跟随贴边" }, OrientLabel(_cfg["orientation"]), null, "自动：贴上下边缘横排、贴左右竖排");
            _chkHover = AddSwitch(cWin, "悬停图标弹出详情抽屉", SettingsData.Flag(_cfg, "hover_details"));

            StackPanel cLaunch = AddCard(p0, "启动与快捷");
            _chkAutostart = AddSwitch(cLaunch, "开机自动启动侧边栏", SettingsData.GetAutostart());
            _chkTray = AddSwitch(cLaunch, "显示托盘图标（右键托盘可开设置）", SettingsData.Flag(_cfg, "show_tray"));
            _txtLaunchZc = AddText(cLaunch, "双击 GLM 角色启动", _cfg["launch_zcode"], "程序路径，留空=不启动");
            _txtLaunchDs = AddText(cLaunch, "双击 DeepSeek 角色启动", _cfg["launch_dsh"], "程序路径，留空=不启动");

            // ===== 页签 1：数据源 =====
            StackPanel p1 = new StackPanel { Margin = new Thickness(12), Visibility = Visibility.Collapsed };
            pages.Children.Add(p1); _tabPages.Add(p1);
            AddTab(bar, "数据源", 1);

            // v2.9.18 数据源卡片化
            StackPanel cDs = AddCard(p1, "DeepSeek");
            _pwdKey = new PasswordBox { FontSize = 12.5, Background = FieldBrush(), Foreground = Brushes.White, BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF), Padding = new Thickness(6, 5, 6, 5) };
            _pwdKey.Password = _cfg["deepseek_key"];
            _txtKey = new TextBox { FontSize = 12.5, Visibility = Visibility.Collapsed, Background = FieldBrush(), Foreground = Brushes.White, BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF), Padding = new Thickness(6, 5, 6, 5) };
            _txtKey.Text = _cfg["deepseek_key"];
            Grid keyHost = new Grid();
            keyHost.Children.Add(_pwdKey);
            keyHost.Children.Add(_txtKey);   // 叠放，互斥切换可见性
            _chkShowKey = new CheckBox { Content = "显示", FontSize = 12, Foreground = Ui.Brush(0xCC, 0xFF, 0xFF, 0xFF), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _chkShowKey.Click += delegate
            {
                if (_chkShowKey.IsChecked == true) { _txtKey.Text = _pwdKey.Password; _txtKey.Visibility = Visibility.Visible; _pwdKey.Visibility = Visibility.Collapsed; }
                else { _pwdKey.Password = _txtKey.Text; _pwdKey.Visibility = Visibility.Visible; _txtKey.Visibility = Visibility.Collapsed; }
            };
            DockPanel keyDock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_chkShowKey, Dock.Right);
            keyDock.Children.Add(_chkShowKey);
            keyDock.Children.Add(keyHost);
            AddRow(cDs, "API Key", keyDock, "platform.deepseek.com 创建");
            Button btnDs = DarkButton("测试连接", delegate
            {
                string key = (_chkShowKey.IsChecked == true ? _txtKey.Text : _pwdKey.Password).Trim();
                _testResult.Text = "DeepSeek: 查询中…";
                string baseUrl = _txtDsBase.Text.Trim();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    DsInfo r = DataFeed.FetchDeepSeek(baseUrl.Length > 0 ? baseUrl : "https://api.deepseek.com", key);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        _testResult.Text = "DeepSeek: " + (r.Ok ? "✓ 余额 " + DataFeed.CurrencySymbol(r.Currency) + r.Balance : "✗ " + r.Error);
                    });
                });
            });
            AddRow(cDs, "连接测试", btnDs, null);
            _txtDsBase = AddText(cDs, "接口地址", _cfg["deepseek_base"], "默认 https://api.deepseek.com");

            StackPanel cZc = AddCard(p1, "GLM 额度（智谱开放平台）");
            _pwdBm = new PasswordBox { FontSize = 12.5, Background = FieldBrush(), Foreground = Brushes.White, BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF), Padding = new Thickness(6, 5, 6, 5) };
            _pwdBm.Password = _cfg["bigmodel_key"];
            _txtBm = new TextBox { FontSize = 12.5, Visibility = Visibility.Collapsed, Background = FieldBrush(), Foreground = Brushes.White, BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF), Padding = new Thickness(6, 5, 6, 5) };
            _txtBm.Text = _cfg["bigmodel_key"];
            Grid bmHost = new Grid();
            bmHost.Children.Add(_pwdBm);
            bmHost.Children.Add(_txtBm);
            _chkShowBm = new CheckBox { Content = "显示", FontSize = 12, Foreground = Ui.Brush(0xCC, 0xFF, 0xFF, 0xFF), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            _chkShowBm.Click += delegate
            {
                if (_chkShowBm.IsChecked == true) { _txtBm.Text = _pwdBm.Password; _txtBm.Visibility = Visibility.Visible; _pwdBm.Visibility = Visibility.Collapsed; }
                else { _pwdBm.Password = _txtBm.Text; _pwdBm.Visibility = Visibility.Visible; _txtBm.Visibility = Visibility.Collapsed; }
            };
            DockPanel bmDock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_chkShowBm, Dock.Right);
            bmDock.Children.Add(_chkShowBm);
            bmDock.Children.Add(bmHost);
            AddRow(cZc, "API Key", bmDock, "bigmodel.cn 控制台创建；官方查询路径，稳定不随 ZCode 桌面端更新失效");
            _txtZcBase = new TextBox
            {
                FontSize = 12.5, Background = FieldBrush(), Foreground = Brushes.White,
                BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF), Padding = new Thickness(6, 5, 6, 5),
                Text = _cfg["zcode_base"],
            };
            Button btnZc = DarkButton("测试连接", delegate
            {
                _testResult.Text = "GLM: 查询中…";
                Dictionary<string, string> c = SettingsData.Load();
                c["zcode_base"] = _txtZcBase.Text.Trim();
                c["bigmodel_key"] = _chkShowBm.IsChecked == true ? _txtBm.Text : _pwdBm.Password;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    ZcInfo r = DataFeed.FetchZcode(c);
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        _testResult.Text = "GLM: " + (r.Ok
                            ? "✓ " + r.Level + " · 5h " + (r.Five.RemainFrac * 100).ToString("0") + "% · 周 " + (r.Week.RemainFrac * 100).ToString("0") + "%"
                            : "✗ " + r.Error);
                    });
                });
            });
            btnZc.Margin = new Thickness(8, 0, 0, 0);
            DockPanel zcDock = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(btnZc, Dock.Right);
            zcDock.Children.Add(btnZc);
            zcDock.Children.Add(_txtZcBase);
            AddRow(cZc, "接口地址", zcDock, "国内 bigmodel.cn / 国际 z.ai（留空自动）");

            StackPanel cCommon = AddCard(p1, "通用");
            _cmbRefresh = AddCombo(cCommon, "数据刷新间隔", new string[] { "1", "2", "5", "10", "15", "30" }, _cfg["refresh_minutes"], " 分钟", "余额与额度的后台轮询周期");

            // ===== 页签 2：关于 =====
            StackPanel p2 = new StackPanel { Margin = new Thickness(12), Visibility = Visibility.Collapsed };
            pages.Children.Add(p2); _tabPages.Add(p2);
            AddTab(bar, "关于", 2);
            // v2.9.18 关于卡片化 + 版本号从程序集读（原写死 v2.3 已脱节）
            StackPanel cAbout = AddCard(p2, "关于");
            Version vAsm = Assembly.GetExecutingAssembly().GetName().Version;
            TextBlock about = new TextBlock
            {
                FontSize = 12.5,
                Foreground = Ui.Brush(0xC8, 0xFF, 0xFF, 0xFF),
                Text = "Agent HUD v" + vAsm.Major + "." + vAsm.Minor + "." + vAsm.Build,
            };
            cAbout.Children.Add(about);
            cAbout.Children.Add(new TextBlock
            {
                FontSize = 11,
                Foreground = Ui.Brush(0x70, 0xFF, 0xFF, 0xFF),
                Text = "HDR 开关 · DeepSeek 余额 · GLM 订阅额度 · 气泡与人声提示",
                Margin = new Thickness(0, 2, 0, 0),
            });
            Button repo = DarkButton("GitHub 仓库", delegate { Ui.OpenUrl("https://github.com/soberkeen/agent-hud"); });
            repo.HorizontalAlignment = HorizontalAlignment.Left;
            repo.Margin = new Thickness(0, 8, 0, 0);
            cAbout.Children.Add(repo);

            // ---- 测试结果（常驻底部） ----
            _testResult = new TextBlock
            {
                FontSize = 12,
                Foreground = Ui.Brush(0xCC, 0x7C, 0xFC, 0x9E),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 6, 2, 4),
                Text = "",
                MaxHeight = 34,
            };
            Grid.SetRow(_testResult, 2);
            root.Children.Add(_testResult);

            // ---- 保存/取消 ----
            StackPanel btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetRow(btns, 3);
            Button save = DarkButton("保存", delegate { SaveAndClose(); });
            save.Background = Ui.Brush(0xFF, 0x1F, 0x9D, 0x63);
            save.BorderBrush = Ui.Brush(0xFF, 0x25, 0xB5, 0x74);
            save.MinWidth = 96;
            save.FontWeight = FontWeights.SemiBold;
            Button cancel = DarkButton("取消", delegate { _saved = true; _host.ApplyPreview(_initialCfg); Close(); });
            cancel.Margin = new Thickness(8, 0, 0, 0);
            btns.Children.Add(save);
            btns.Children.Add(cancel);
            root.Children.Add(btns);

            Closed += delegate
            {
                if (!_saved) _host.ApplyPreview(_initialCfg);   // 未保存关闭：还原预览改动
            };

            SwitchTab(0);

            // 实时预览挂接：选择类控件一变就套用
            foreach (ComboBox cb in new ComboBox[] { _cmbRefresh, _cmbLow, _cmbMid, _cmbMoodSrc, _cmbFs, _cmbDock, _cmbOrient, _cmbSkin, _cmbBlurTint, _cmbBubbleDir, _cmbDsWarn, _cmbDsDaze })
                cb.SelectionChanged += delegate { LivePreview(); };
            foreach (CheckBox ck in new CheckBox[] { _chkWatchToasts, _chkVoice, _chkTray, _chkHover, _chkShowDs, _chkShowZc })
                ck.Click += delegate { LivePreview(); };
            _txtLaunchZc.TextChanged += delegate { LivePreview(); };
            _txtLaunchDs.TextChanged += delegate { LivePreview(); };
        }

        // 页签：胶囊式手动实现（v2.9.18）——选中薄荷绿胶囊，未选透明+悬停微亮
        private int _selTab;
        private void AddTab(StackPanel bar, string label, int index)
        {
            Border b = new Border
            {
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(18, 6, 18, 7),
                Background = Brushes.Transparent,
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand,
            };
            TextBlock t = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Ui.Brush(0xB8, 0xFF, 0xFF, 0xFF),
            };
            b.Child = t;
            int i = index;
            b.MouseLeftButtonDown += delegate { SwitchTab(i); };
            b.MouseEnter += delegate { if (_selTab != i) b.Background = Ui.Brush(0x22, 0xFF, 0xFF, 0xFF); };
            b.MouseLeave += delegate { if (_selTab != i) b.Background = Brushes.Transparent; };
            bar.Children.Add(b);
            _tabBtns.Add(b);
        }

        private void SwitchTab(int sel)
        {
            _selTab = sel;
            for (int k = 0; k < _tabBtns.Count && k < _tabPages.Count; k++)
            {
                bool on = k == sel;
                _tabBtns[k].Background = on ? Ui.Brush(0xFF, 0x1F, 0x9D, 0x63) : Brushes.Transparent;
                ((TextBlock)_tabBtns[k].Child).Foreground = on ? Brushes.White : Ui.Brush(0xB8, 0xFF, 0xFF, 0xFF);
                _tabPages[k].Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private BitmapSource TryIcon()
        {
            try
            {
                using (SD.Icon ic = SD.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location))
                {
                    BitmapSource bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                        ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    return bs;
                }
            }
            catch { return null; }
        }

        private Brush FieldBrush() { return Ui.Brush(0xFF, 0x28, 0x2A, 0x30); }

        // ---------- v2.9.18 视觉套件：卡片分组 + 两栏行 + 开关 ----------

        // 卡片：圆角分组容器，返回内容面板（卡片间 12 间距）
        private StackPanel AddCard(StackPanel sp, string title)
        {
            Border card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Ui.Brush(0xFF, 0x20, 0x22, 0x27),
                BorderBrush = Ui.Brush(0x24, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(14, 11, 14, 12),
            };
            StackPanel inner = new StackPanel();
            inner.Children.Add(new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush(0xFF, 0x7C, 0xFC, 0x9E), Margin = new Thickness(0, 0, 0, 8) });
            card.Child = inner;
            sp.Children.Add(card);
            return inner;
        }

        // 两栏行：左标签（170 定宽，可带灰字 hint）+ 右控件撑满
        private void AddRow(StackPanel card, string label, FrameworkElement control, string hint)
        {
            Grid g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            ColumnDefinition c0 = new ColumnDefinition(); c0.Width = new GridLength(170);
            ColumnDefinition c1 = new ColumnDefinition(); c1.Width = new GridLength(1, GridUnitType.Star);
            g.ColumnDefinitions.Add(c0);
            g.ColumnDefinitions.Add(c1);
            StackPanel left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = label, FontSize = 12.5, Foreground = Ui.Brush(0xE8, 0xFF, 0xFF, 0xFF), TextWrapping = TextWrapping.Wrap });
            if (hint != null && hint.Length > 0)
                left.Children.Add(new TextBlock { Text = hint, FontSize = 11, Foreground = Ui.Brush(0x70, 0xFF, 0xFF, 0xFF), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 10, 0) });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);
            control.SetValue(Grid.ColumnProperty, 1);
            control.VerticalAlignment = VerticalAlignment.Center;
            control.Margin = new Thickness(10, 0, 0, 0);
            g.Children.Add(control);
            card.Children.Add(g);
        }

        // 开关模板（XamlReader 内嵌）：40×20 轨道 + 14 圆钮，选中薄荷绿+钮右移
        private const string SwitchXaml =
            "<ControlTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" TargetType=\"CheckBox\">"
          + "<Grid Width=\"40\" Height=\"20\">"
          + "<Border x:Name=\"track\" CornerRadius=\"10\" Background=\"#FF3A3D44\" BorderBrush=\"#33FFFFFF\" BorderThickness=\"1\"/>"
          + "<Ellipse x:Name=\"thumb\" Width=\"14\" Height=\"14\" Fill=\"#FFC8CCD4\" HorizontalAlignment=\"Left\" Margin=\"3,0,0,0\"/>"
          + "</Grid>"
          + "<ControlTemplate.Triggers>"
          + "<Trigger Property=\"IsChecked\" Value=\"True\">"
          + "<Setter TargetName=\"track\" Property=\"Background\" Value=\"#FF1F9D63\"/>"
          + "<Setter TargetName=\"thumb\" Property=\"Fill\" Value=\"White\"/>"
          + "<Setter TargetName=\"thumb\" Property=\"HorizontalAlignment\" Value=\"Right\"/>"
          + "<Setter TargetName=\"thumb\" Property=\"Margin\" Value=\"0,0,3,0\"/>"
          + "</Trigger>"
          + "</ControlTemplate.Triggers>"
          + "</ControlTemplate>";

        // 开关行：替代旧 AddCheck 的布尔项（字段仍为 CheckBox，Click 事件语义不变）
        private CheckBox AddSwitch(StackPanel card, string label, bool isOn)
        {
            CheckBox cb = new CheckBox { IsChecked = isOn, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
            cb.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(SwitchXaml);
            AddRow(card, label, cb, null);
            return cb;
        }

        // 下拉行：撑满右列（不再 130 定宽）
        private ComboBox AddCombo(StackPanel sp, string label, string[] options, string current, string suffix, string hint)
        {
            ComboBox cb = new ComboBox
            {
                FontSize = 12.5,
                Height = 28,
                Background = FieldBrush(),
            };
            foreach (string o in options) cb.Items.Add(o + (suffix != null ? suffix : ""));
            int idx = Array.IndexOf(options, current);
            if (idx < 0 && !string.IsNullOrEmpty(current)) { cb.Items.Add(current + (suffix != null ? suffix : "")); idx = cb.Items.Count - 1; }   // 自定义值保留，不静默改写
            cb.SelectedIndex = idx >= 0 ? idx : 0;
            AddRow(sp, label, cb, hint);
            return cb;
        }

        // 滑条行：滑条撑满 + 右侧随动数值徽标
        private Slider AddSlider(StackPanel sp, string label, double min, double max, double current)
        {
            DockPanel row = new DockPanel { LastChildFill = true };
            TextBlock val = new TextBlock
            {
                Text = ((int)current).ToString(),
                FontSize = 12.5,
                Foreground = Ui.Brush(0xEE, 0xFF, 0xFF, 0xFF),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                MinWidth = 26,
                TextAlignment = TextAlignment.Right,
            };
            Slider s = new Slider
            {
                Minimum = min,
                Maximum = max,
                Value = current,
                IsSnapToTickEnabled = true,
                TickFrequency = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
            };
            s.ValueChanged += delegate { val.Text = ((int)s.Value).ToString(); };
            DockPanel.SetDock(val, Dock.Right);
            row.Children.Add(val);
            row.Children.Add(s);
            AddRow(sp, label, row, null);
            return s;
        }

        // 文本行
        private TextBox AddText(StackPanel sp, string label, string current, string hint)
        {
            TextBox tb = new TextBox
            {
                FontSize = 12.5,
                Background = FieldBrush(),
                Foreground = Brushes.White,
                BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF),
                Padding = new Thickness(6, 5, 6, 5),
                Text = current,
            };
            AddRow(sp, label, tb, hint);
            return tb;
        }

        private Button DarkButton(string label, RoutedEventHandler onClick)
        {
            Button b = new Button
            {
                Content = label,
                FontSize = 12.5,
                Cursor = Cursors.Hand,
                Padding = new Thickness(14, 5, 14, 6),
                Background = Ui.Brush(0xFF, 0x33, 0x36, 0x3D),
                Foreground = Brushes.White,
                BorderBrush = Ui.Brush(0x44, 0xFF, 0xFF, 0xFF),
            };
            b.Click += onClick;
            b.MouseEnter += delegate { b.Opacity = 0.85; };
            b.MouseLeave += delegate { b.Opacity = 1; };
            return b;
        }

        // 额度变色阈值行：红/黄双下拉（见底=红档，中等=黄档）
        private void AddThresholds(StackPanel sp, string low, string mid)
        {
            StackPanel row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = "见底", FontSize = 12, Foreground = Ui.Brush(0xCC, 0xFF, 0x8B, 0x8B), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) });
            _cmbLow = new ComboBox { FontSize = 12.5, Width = 64, Height = 26, Background = FieldBrush() };
            foreach (string o in new string[] { "5", "10", "15", "20", "25", "30" }) _cmbLow.Items.Add(o);
            _cmbLow.SelectedIndex = Math.Max(0, Array.IndexOf(new string[] { "5", "10", "15", "20", "25", "30" }, low));
            row.Children.Add(_cmbLow);
            row.Children.Add(new TextBlock { Text = "  中等", FontSize = 12, Foreground = Ui.Brush(0xCC, 0xFF, 0xD2, 0x4A), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) });
            _cmbMid = new ComboBox { FontSize = 12.5, Width = 64, Height = 26, Background = FieldBrush() };
            foreach (string o in new string[] { "30", "40", "50", "60", "70" }) _cmbMid.Items.Add(o);
            _cmbMid.SelectedIndex = Math.Max(0, Array.IndexOf(new string[] { "30", "40", "50", "60", "70" }, mid));
            row.Children.Add(_cmbMid);
            AddRow(sp, "GLM 额度变色阈值", row, "剩余额度低于黄档显黄、低于红档显红");
        }

        private string DirLabel(string v)
        {
            if (v == "right") return "永远向右";
            if (v == "left") return "永远向左";
            return "自动";
        }

        private string VeilLabel(string v)
        {
            if (v == "18") return "清透";
            if (v == "55") return "深邃";
            return "标准";
        }

        private string SkinLabel(string v)
        {
            if (v == "blur-light") return "白色毛玻璃";
            if (v == "dock") return "macOS Dock";
            return "黑色毛玻璃";
        }

        private Dictionary<string, string> CollectUi()
        {
            Dictionary<string, string> d = new Dictionary<string, string>(_cfg);
            d["deepseek_key"] = _chkShowKey.IsChecked == true ? _txtKey.Text : _pwdKey.Password;
            d["bigmodel_key"] = _chkShowBm.IsChecked == true ? _txtBm.Text : _pwdBm.Password;
            d["deepseek_base"] = string.IsNullOrWhiteSpace(_txtDsBase.Text) ? "https://api.deepseek.com" : _txtDsBase.Text.Trim();
            d["zcode_base"] = _txtZcBase.Text.Trim();
            d["refresh_minutes"] = ComboValue(_cmbRefresh, " 分钟");
            d["warn_low"] = ComboValue(_cmbLow, null);
            d["warn_mid"] = ComboValue(_cmbMid, null);
            d["ds_warn"] = ComboValue(_cmbDsWarn, null);
            d["ds_daze"] = ComboValue(_cmbDsDaze, null);
            d["hover_details"] = _chkHover.IsChecked == true ? "true" : "false";
            d["show_tray"] = _chkTray.IsChecked == true ? "true" : "false";
            d["voice_on"] = _chkVoice.IsChecked == true ? "true" : "false";
            d["voice_volume"] = ((int)_sldVoice.Value).ToString();
            d["show_ds"] = _chkShowDs.IsChecked == true ? "true" : "false";
            d["show_zc"] = _chkShowZc.IsChecked == true ? "true" : "false";
            d["launch_zcode"] = _txtLaunchZc.Text.Trim();
            d["launch_dsh"] = _txtLaunchDs.Text.Trim();
            d["zc_mood_source"] = (string)_cmbMoodSrc.SelectedItem ?? "five";
            d["fullscreen_action"] = new string[] { "hide", "tuck", "none" }[Math.Max(0, _cmbFs.SelectedIndex)];
            d["dock_action"] = new string[] { "hide", "pin" }[Math.Max(0, _cmbDock.SelectedIndex)];
            d["orientation"] = new string[] { "vertical", "horizontal", "auto" }[Math.Max(0, _cmbOrient.SelectedIndex)];
            d["skin"] = new string[] { "blur-dark", "blur-light", "dock" }[Math.Max(0, _cmbSkin.SelectedIndex)];
            d["blur_veil"] = new string[] { "18", "30", "55" }[Math.Max(0, _cmbBlurTint.SelectedIndex)];
            d["bubble_dir"] = new string[] { "auto", "right", "left" }[Math.Max(0, _cmbBubbleDir.SelectedIndex)];
            return d;
        }

        private void LivePreview()
        {
            try
            {
                Dictionary<string, string> d = CollectUi();
                if (d["show_ds"] != "true" && d["show_zc"] != "true") return;   // 全关非法，不预览
                _host.ApplyPreview(d);
            }
            catch { }
        }

        private string FsLabel(string v)
        {
            if (v == "tuck") return "缩边显示";
            if (v == "none") return "保持显示";
            return "自动隐藏";
        }

        // v2.9.13 贴边行为/布局方向下拉标签
        private string DockActLabel(string v)
        {
            if (v == "pin") return "仅吸附";
            return "吸附隐藏";
        }

        private string OrientLabel(string v)
        {
            if (v == "horizontal") return "横向";
            if (v == "auto") return "自动跟随贴边";
            return "竖向";
        }

        private string ComboValue(ComboBox cb, string suffix)
        {
            string s = cb.SelectedItem as string;
            if (s == null) return "";
            return suffix != null ? s.Replace(suffix, "") : s;
        }

        private void SaveAndClose()
        {
            if (_chkShowDs.IsChecked != true && _chkShowZc.IsChecked != true)
            {
                _testResult.Text = "至少保留一个角色，否则侧边栏只剩 HDR 开关。";
                _testResult.Foreground = Ui.Brush(0xFF, 0xFF, 0xB0, 0xB0);
                return;
            }
            Dictionary<string, string> d = CollectUi();
            try
            {
                SecretStore.Set(d["deepseek_key"].Trim());
                d["deepseek_key"] = SecretStore.Get();
                SecretStore.SetBigModel(d["bigmodel_key"].Trim());
                d["bigmodel_key"] = SecretStore.GetBigModel();
                SettingsData.Save(d);
                SettingsData.SetAutostart(_chkAutostart.IsChecked == true);
                _saved = true;
                _host.ApplyConfigChanged();
                Close();
            }
            catch (Exception ex)
            {
                // 凭据管理器/ini 写入失败（服务未启动、文件只读）不该闪退——留在设置页报错，改动可重试
                _testResult.Text = "保存失败：" + ex.Message;
                _testResult.Foreground = Ui.Brush(0xFF, 0xFF, 0xB0, 0xB0);
            }
        }
    }

    // ---------- Win11 系统级 Acrylic 背景（DWMWA_SYSTEMBACKDROP_TYPE，22H2+） ----------
    internal static class DwmBackdrop
    {
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        [StructLayout(LayoutKind.Sequential)]
        private struct MARGINS { public int L, R, T, B; }

        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

        public static void Apply(IntPtr hwnd, bool enable, bool darkMode)
        {
            int dark = darkMode ? 1 : 0, acrylic = enable ? 3 : 1, round = 2;
            MARGINS m = new MARGINS(); m.L = -1; m.R = -1; m.T = -1; m.B = -1;
            DwmExtendFrameIntoClientArea(hwnd, ref m);
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, 4);
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, 4);
        }
    }

    // ---------- 面板皮肤 ----------
    internal static class Skins
    {
        public static bool IsLight(string skin) { return skin == "blur-light" || skin == "dock"; }
    }

    // ---------- 事件通道：drop 目录 + 响应目录（hooks/第三方写入，HUD 监听弹出） ----------
    internal static class EventChannel
    {
        public static string BaseDir()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHUD", "events");
        }
        public static string DropDir() { return Path.Combine(BaseDir(), "drop"); }
        public static string RespDir() { return Path.Combine(BaseDir(), "resp"); }
        public static void EnsureDirs()
        {
            try { Directory.CreateDirectory(DropDir()); Directory.CreateDirectory(RespDir()); } catch { }
        }
        public static void CleanupOld()
        {
            try
            {
                DateTime now = DateTime.Now;
                foreach (string f in Directory.GetFiles(DropDir(), "*.json"))
                    if (File.GetLastWriteTime(f) < now.AddMinutes(-10)) File.Delete(f);   // drop 残留 10 分钟清理
                foreach (string f in Directory.GetFiles(RespDir(), "*.json"))
                    if (File.GetLastWriteTime(f) < now.AddMinutes(-10)) File.Delete(f);   // resp 残留 10 分钟清理
            }
            catch { }
        }
        public static string WriteRequest(string id, string app, string kind, string title, string body, string[] buttons, int timeoutSec)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            var d = new Dictionary<string, object>();
            d["id"] = id; d["app"] = app; d["kind"] = kind;
            d["title"] = title; d["body"] = body;
            d["buttons"] = buttons;
            d["timeout"] = timeoutSec;
            d["created"] = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            string json = js.Serialize(d);
            EnsureDirs();
            File.WriteAllText(Path.Combine(DropDir(), id + ".json"), json, new UTF8Encoding(false));   // 无 BOM：Node JSON.parse 不接受 BOM
            return Path.Combine(DropDir(), id + ".json");
        }
        public static void WriteResponse(string id, string button, bool timeout)
        {
            try
            {
                JavaScriptSerializer js = new JavaScriptSerializer();
                var d = new Dictionary<string, object>();
                d["id"] = id; d["button"] = button; d["timeout"] = timeout;
                string json = js.Serialize(d);
                Directory.CreateDirectory(RespDir());
                // 原子写：tmp + rename（DSH 侧 200ms 轮询可能读到半截文件）
                string final = Path.Combine(RespDir(), id + ".json");
                string tmp = final + "." + osPid + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));   // 无 BOM：DSH 侧 JSON.parse 拒收 BOM，会把 resp 永远当未就绪
                if (File.Exists(final)) File.Delete(final);
                File.Move(tmp, final);
            }
            catch { }
        }

        private static int osPid = System.Diagnostics.Process.GetCurrentProcess().Id;

        // ---------- 弹窗人声提示音（v2.9.8）：定稿素材内嵌（Voice.Fish/Fox.mp3），MediaPlayer 异步播不阻塞 -confirm 回传 ----------
        // v2.9.9：双角色同弹改顺序队列——各播各的（后到排队，不再互掐）；同角色连弹去重只出一声
        internal static class VoiceCue
        {
            private static MediaPlayer _player;
            public static double VolumePercent = 80;   // 设置页滑条即时写入（ApplyPreview/启动）
            private static string _fishPath, _foxPath;
            private static readonly Queue<string> _queue = new Queue<string>();
            private static DispatcherTimer _pump;
            private static DateTime _busyUntil;
            private const int FishMs = 2000, FoxMs = 850, GapMs = 150;   // 实长 1.87s / 0.62s + 余量

            // app=="dsh" → 大肥鱼「deep~deep~」；其余被接管气泡 → 狐狸娘「噶漏姆」
            public static void Play(string app)
            {
                try
                {
                    string want = app == "dsh" ? "fish" : "fox";
                    if (_queue.Contains(want)) return;   // 同角色已在队列：连弹只出一声
                    _queue.Enqueue(want);
                    while (_queue.Count > 3) _queue.Dequeue();   // 爆量丢最旧，保最新
                    if (_pump == null)
                    {
                        _pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                        _pump.Tick += delegate { Pump(); };
                        _pump.Start();
                    }
                }
                catch { }
            }

            private static void Pump()
            {
                try
                {
                    // 队列排空且不在播放中 → 停泵（原实现启动后 100ms 定时器永不停，白占 UI 线程 10 次/秒）
                    if (_queue.Count == 0)
                    {
                        if (DateTime.Now >= _busyUntil) _pump.Stop();
                        return;
                    }
                    if (DateTime.Now < _busyUntil) return;
                    string which = _queue.Dequeue();
                    if (which == "fish")
                    {
                        if (_fishPath == null) _fishPath = Extract("Voice.Fish.mp3");
                        if (_fishPath == null) return;
                        Start(_fishPath, FishMs);
                    }
                    else
                    {
                        if (_foxPath == null) _foxPath = Extract("Voice.Fox.mp3");
                        if (_foxPath == null) return;
                        Start(_foxPath, FoxMs);
                    }
                }
                catch { }
            }

            private static void Start(string path, int clipMs)
            {
                if (_player == null) _player = new MediaPlayer();
                _player.Stop(); _player.Close();
                _player.Open(new Uri(path, UriKind.Absolute));
                _player.Volume = Math.Max(0, Math.Min(1, VolumePercent / 100.0));
                _player.Play();
                _busyUntil = DateTime.Now.AddMilliseconds(clipMs + GapMs);
            }

            // MediaPlayer 只吃 URI：内嵌 mp3 首次解到 %LOCALAPPDATA%\AgentHUD\voice\，此后直接复用
            private static string Extract(string resName)
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentHUD", "voice");
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, resName);
                    if (File.Exists(path)) return path;
                    using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(resName))
                    {
                        if (s == null) return null;
                        using (FileStream f = new FileStream(path, FileMode.Create, FileAccess.Write))
                        {
                            byte[] buf = new byte[8192];
                            int n;
                            while ((n = s.Read(buf, 0, buf.Length)) > 0) f.Write(buf, 0, n);
                        }
                    }
                    return path;
                }
                catch { return null; }
            }
        }

        /// drop 文件是否已被 DSH 侧删走（原生 UI 先裁决 → 对方收走了文件）
        public static bool IsDropFileGone(string id)
        {
            try { return !File.Exists(Path.Combine(DropDir(), id + ".json")); }
            catch { return false; }
        }
        public static string ReadResponse(string id, out bool timeout)
        {
            timeout = false;
            try
            {
                string p = Path.Combine(RespDir(), id + ".json");
                if (!File.Exists(p)) return null;
                JavaScriptSerializer js = new JavaScriptSerializer();
                IDictionary<string, object> d = js.DeserializeObject(File.ReadAllText(p, Encoding.UTF8)) as IDictionary<string, object>;
                object b; d.TryGetValue("button", out b);
                object t; d.TryGetValue("timeout", out t);
                timeout = t is bool && (bool)t;
                return b == null ? null : b.ToString();
            }
            catch { return null; }
        }
    }

    // ---------- 通知/确认气泡（角色头顶弹出，皮肤材质联动） ----------
    internal class NotifyBubble
    {
        public readonly string Id, App, Kind;
        public readonly Popup Popup;
        private readonly Border _frame;
        private readonly TextBlock _title, _body;
        private readonly StackPanel _btnRow;
        private readonly DispatcherTimer _life;
        private Border _tail;
        private Grid _outer;
        public event Action<NotifyBubble, string> ButtonClick;   // 确认按钮（label）
        public event Action<NotifyBubble> Closed;

        public NotifyBubble(string id, string app, string kind, string title, string body, string[] buttons, int timeoutSec, Brush frameBrush, bool darkText)
        {
            Id = id; App = app; Kind = kind;
            Popup = new Popup();
            Popup.AllowsTransparency = true;
            Popup.StaysOpen = true;
            Popup.Placement = PlacementMode.Absolute;
            _frame = new Border();
            _frame.CornerRadius = new CornerRadius(12);
            _frame.Background = frameBrush;                  // 与 HUD 面板同源材质
            _frame.BorderBrush = Ui.Brush(0x4D, 0xFF, 0xFF, 0xFF);
            _frame.BorderThickness = new Thickness(1);
            _frame.HorizontalAlignment = HorizontalAlignment.Left;   // 防止 Stretch 撑满
            _frame.VerticalAlignment = VerticalAlignment.Top;
            _frame.MaxWidth = 320;   // 长文本换行上限
            _frame.Padding = new Thickness(12);
            StackPanel sp = new StackPanel();
            _title = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Foreground = darkText ? Ui.Brush(0xF0, 0x14, 0x16, 0x1C) : Ui.Brush(0xFF, 0xF4, 0xF6, 0xFA) };
            sp.Children.Add(_title);
            _body = new TextBlock { Text = body, FontSize = 12, Foreground = darkText ? Ui.Brush(0xD0, 0x30, 0x32, 0x3A) : Ui.Brush(0xCC, 0xCC, 0xCC, 0xCC), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
            sp.Children.Add(_body);
            if (buttons != null && buttons.Length > 0)
            {
                _btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
                foreach (string label in buttons)
                {
                    Button b = new Button
                    {
                        Content = label,
                        Tag = label,
                        FontSize = 12.5,
                        Cursor = Cursors.Hand,
                        Padding = new Thickness(12, 3, 12, 4),
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    b.Click += delegate { if (ButtonClick != null) ButtonClick(this, label); };
                    _btnRow.Children.Add(b);
                }
                sp.Children.Add(_btnRow);
            }
            _frame.Child = sp;
            // 外框：尾巴所在侧留 10px 外溢空间；尾巴 = 旋转 45° 的菱形，材质同气泡
            _outer = new Grid { Margin = new Thickness(0, 0, 0, 0) };
            _outer.Children.Add(_frame);
            _tail = new Border
            {
                Width = 11, Height = 11,
                CornerRadius = new CornerRadius(2),
                Background = frameBrush,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(45),
                IsHitTestVisible = false,
            };
            _outer.Children.Add(_tail);
            Popup.Child = _outer;
            if (kind != "confirm")
            {
                // notify：按请求 timeout 自动收摊（协议 §2：HUD 倒计时用 timeout 字段）——
                // 此前硬编码 8s，与 DSH v0.2.0 notify timeout=8 巧合一致才未穿帮
                _life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(3, timeoutSec)) };
                _life.Tick += delegate { Close(); };
                _life.Start();
            }
        }

        public bool Visible { get { return Popup.IsOpen; } }

        // 展开定位：edgeX = 气泡尾侧的屏幕 X（紧贴 HUD 边缘）；tailSide = 尾巴在气泡左/右缘；anchorY = 角色 Y
        // 气泡尺寸自适应文本，Loaded 后微调使尾侧紧贴 HUD 边缘
        public void OpenAt(double edgeX, double anchorY, string tailSide, double top)
        {
            bool tailRight = tailSide == "right";
            // edgeX = 气泡尾侧边缘的屏幕 X：尾在右（气泡在 HUD 左）→ 左缘 = edgeX - 宽度；
            // 尾在左（气泡在 HUD 右）→ 左缘 = edgeX。v2.9.2 重构时两分支写反，气泡整面盖住 HUD。
            Popup.HorizontalOffset = tailRight ? edgeX - 288 : edgeX;
            Popup.VerticalOffset = top;
            Popup.IsOpen = true;   // v2.9.3 修复：v2.9.2 气泡自适应重构时这行被吞，气泡从未真正弹出（"shown ok"只代表没抛异常）
            Dispatcher.CurrentDispatcher.BeginInvoke((Action)delegate
            {
                try
                {
                    double actualW = _frame.ActualWidth > 0 ? _frame.ActualWidth : 264;
                    double offset = tailRight ? edgeX - actualW : edgeX;
                    Popup.HorizontalOffset = offset;
                    double tx = tailRight ? actualW - 3 : -3;
                    double fh = _frame.ActualHeight > 0 ? _frame.ActualHeight : 100;
                    double ty = Math.Max(8, Math.Min(fh - 16, anchorY - Popup.VerticalOffset - 5));
                    _tail.HorizontalAlignment = HorizontalAlignment.Left;
                    _tail.VerticalAlignment = VerticalAlignment.Top;
                    _tail.Margin = new Thickness(tx, ty, 0, 0);
                }
                catch { }
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }



        public void Close()
        {
            // confirm 气泡没有 _life（超时由 ShowEventBubble 的 toTimer 统管）——
            // 无守卫时点按钮/超时/drop 被收走三条收摊路径全部 NRE 闪退（v2.9.5 修复）
            if (_life != null) _life.Stop();
            if (Popup.IsOpen) { Popup.IsOpen = false; if (Closed != null) Closed(this); }
        }

        public void Restyle(Brush frameBrush, bool darkText)
        {
            _frame.Background = frameBrush;
            if (_tail != null) _tail.Background = frameBrush;
            _title.Foreground = darkText ? Ui.Brush(0xF0, 0x14, 0x16, 0x1C) : Ui.Brush(0xFF, 0xF4, 0xF6, 0xFA);
            _body.Foreground = darkText ? Ui.Brush(0xD0, 0x30, 0x32, 0x3A) : Ui.Brush(0xCC, 0xCC, 0xCC, 0xCC);
            foreach (Button b in _btnRow == null ? new Button[0] : _btnRow.Children.OfType<Button>())
            {
                b.Foreground = darkText ? Ui.Brush(0xF0, 0x14, 0x16, 0x1C) : Ui.Brush(0xFF, 0xF4, 0xF6, 0xFA);
                b.BorderBrush = darkText ? Ui.Brush(0x66, 0x10, 0x10, 0x14) : Ui.Brush(0x55, 0xFF, 0xFF, 0xFF);
            }
        }
    }

    // ---------- 侧边栏（v1.4：原位抽屉展开 + HDR 双击确认） ----------

    public class Widget : Window
    {
        private const double Sliver = 12;   // 半隐藏时保留可见的宽度
        private const double SnapPx = 28;   // 距边缘多少像素内判定为吸附
        private const double DsDrawerH = 40;   // DeepSeek 抽屉展开高（纯余额一行）
        private const double ZcDrawerH = 54;   // ZCode 抽屉展开高（34 圈+标签）
        private const double ClosedH = 268;    // 抽屉全收起（双角色）+ 把手行 的窗口高度
        private const double RowH = 76;        // 单个角色行高（隐藏角色时从 ClosedH 扣除）
        // v2.9.15 横向条几何：把手行16+行76+底垫16（上下对称）；抽屉统一向右弹出（面板宽恒定）
        private const double HBarH = 108;      // 横向收起高（把手行16+行76+底垫16）
        private const double HRowW = 104;      // 横向角色行单元宽（与竖向窗宽一致，内部布局零改动）
        private const double HHdrW = 76, HPadW = 6;
        private const double DsDrawerW = 112, ZcDrawerW = 112;   // 横向抽屉右弹面板宽
        private double _windowH = ClosedH;     // 当前窗口高度基准值（动画起点/终点计算用）
        private string _orient = "v";          // 当前已应用的朝向：v=竖向 h=横向

        // 当前配置下的收起高度（隐藏角色会减行高；分隔线 7px 在行内已含，单角色减 1 条 mid sep≈7）
        // v2.9.13：横向时收起高恒为 HBarH（行隐藏减宽不减高，见 ClosedWidthNow）
        private double ClosedHeightNow()
        {
            if (_orient == "h") return HBarH;
            double h = ClosedH;
            bool ds = SettingsData.Flag(_cfg, "show_ds"), zc = SettingsData.Flag(_cfg, "show_zc");
            if (!ds) h -= RowH;
            if (!zc) h -= RowH;
            if (!(ds && zc)) h -= 7;
            return h;
        }

        // 横向收起宽：HDR76+pad6+可见角色行×104+分隔线（双行2条14/单行1条7）；把手是全宽顶条不计宽
        private double ClosedWidthNow()
        {
            bool ds = SettingsData.Flag(_cfg, "show_ds"), zc = SettingsData.Flag(_cfg, "show_zc");
            int rows = (ds ? 1 : 0) + (zc ? 1 : 0);
            return HHdrW + HPadW + rows * HRowW + (rows > 1 ? 14 : rows == 1 ? 7 : 0);
        }

        // v2.9.13：宽高随开合伸缩（纵向高变；横向高恒定、宽=行宽+右弹抽屉）。
        // 两朝向都必须显式写两轴——切回竖向时残留的横向宽不重置就是"UI 变宽"bug。
        // 贴底补偿方向：底边固定 Top_new = Top - (H_new - H_old)，与 AnimateDrawer 动画同向（v2.9.15 修反向）
        private void UpdateHeightNow()
        {
            bool h = _orient == "h";
            double drawersH = (_openDs ? DsDrawerH : 0) + (_openZc ? ZcDrawerH : 0);
            double drawersW = (_openDs ? DsDrawerW : 0) + (_openZc ? ZcDrawerW : 0);
            double targetH = h ? HBarH : ClosedHeightNow() + drawersH;
            double targetW = h ? ClosedWidthNow() + drawersW : 104;
            if (_dock == "bottom" && !h && Math.Abs(targetH - _windowH) > 0.5) Top -= targetH - _windowH;
            BeginAnimation(Window.HeightProperty, null);
            BeginAnimation(Window.WidthProperty, null);
            Height = targetH;
            Width = targetW;
            _windowH = targetH;
        }

        // ---------- v2.9.13 朝向：竖向（默认）/横向/自动（贴上下横、贴左右竖、悬浮保持上次） ----------

        private string EffectiveOrientation()
        {
            string s;
            try { s = _cfg["orientation"]; } catch { s = "vertical"; }
            if (s == "horizontal") return "h";
            if (s == "auto")
            {
                if (_dock == "top" || _dock == "bottom") return "h";
                if (_dock == "left" || _dock == "right") return "v";
                return _orient;   // 悬浮：保持当前朝向
            }
            return "v";
        }

        // dock/设置变化后调用：朝向变了才重建（重建有视觉成本，幂等跳过）
        private void EnsureLayout()
        {
            string want = EffectiveOrientation();
            if (want == _orient) return;
            _orient = want;
            ArrangeOrientation();
            ResetDrawerGeometry();
            UpdateHeightNow();
        }

        // 朝向切换后重置抽屉格几何（纵向动高、横向动宽；切换瞬间清掉对方轴的动画残留）
        private void ResetDrawerGeometry()
        {
            bool h = _orient == "h";
            Grid[] drawers = new Grid[] { _dsDrawer, _zcDrawer };
            bool[] opens = new bool[] { _openDs, _openZc };
            double[] wT = new double[] { DsDrawerW, ZcDrawerW };
            double[] hT = new double[] { DsDrawerH, ZcDrawerH };
            for (int i = 0; i < 2; i++)
            {
                drawers[i].BeginAnimation(FrameworkElement.WidthProperty, null);
                drawers[i].BeginAnimation(FrameworkElement.HeightProperty, null);
                drawers[i].Width = h ? (opens[i] ? wT[i] : 0) : double.NaN;
                drawers[i].Height = h ? double.NaN : (opens[i] ? hT[i] : 0);
            }
        }

        // 共享 cell 重排：元素只建一次，换朝向仅改父容器与几何属性（事件委托全部保留）
        private void ArrangeOrientation()
        {
            bool h = _orient == "h";
            _stackV.Children.Clear();
            _barH.Children.Clear();
            _stackH.Children.Clear();
            _panelGrid.Children.Clear();
            StyleCells(h);
            if (!h)
            {
                _stackV.Children.Add(_handleCell);
                _stackV.Children.Add(_hdrCell);
                _stackV.Children.Add(_sepTop);
                _stackV.Children.Add(_dsRow);
                _stackV.Children.Add(_dsDrawer);
                _stackV.Children.Add(_sepMid);
                _stackV.Children.Add(_zcRow);
                _stackV.Children.Add(_zcDrawer);
                _stackV.Children.Add(_padCell);
                _panelGrid.Children.Add(_stackV);
            }
            else
            {
                // 行内与竖向同构交错：HDR|分隔|DS|DS抽屉|分隔|ZC|ZC抽屉|pad——谁的抽屉弹谁右边（v2.9.16）
                _barH.Children.Add(_hdrCell);
                _barH.Children.Add(_sepTop);
                _barH.Children.Add(_dsRow);
                _barH.Children.Add(_dsDrawer);
                _barH.Children.Add(_sepMid);
                _barH.Children.Add(_zcRow);
                _barH.Children.Add(_zcDrawer);
                _barH.Children.Add(_padCell);
                // 列：把手行（顶）+ 行 + 底垫（与把手行对称，v2.9.14 用户反馈）
                _stackH.Children.Add(_handleCell);
                _stackH.Children.Add(_barH);
                _stackH.Children.Add(_padCell2);
                _panelGrid.Children.Add(_stackH);
            }
        }

        // 朝向相关的几何样式（尺寸属性随朝向翻转；颜色由 ApplySkin/ApplySkinColors 管，此处不动）
        private void StyleCells(bool h)
        {
            // 把手两朝向同为顶部横条 46×5（竖=面板顶；横=横条顶行），无朝向差异
            _handleCell.Height = 16;
            _handleCell.Width = double.NaN;
            _handlePill.Width = 46;
            _handlePill.Height = 5;
            // HDR 区：竖=高76 撑满宽；横=宽76
            _hdrCell.Height = h ? double.NaN : 76;
            _hdrCell.Width = h ? HHdrW : double.NaN;
            // 分隔线：竖=横线 1px 高；横=竖线 1px 宽
            StyleSep(_sepTop, h);
            StyleSep(_sepMid, h);
            // 角色行：横排单元定宽 104（内部 74 图标+状态点布局与竖向完全一致）
            _dsRow.Width = h ? HRowW : double.NaN;
            _zcRow.Width = h ? HRowW : double.NaN;
            _dsRow.Height = h ? double.NaN : 76;
            _zcRow.Height = h ? double.NaN : 76;
            // pad：竖=底部 6 高；横=行右端 6 宽（底部 16 对称垫由 _padCell2 承担）
            _padCell.Height = h ? double.NaN : 6;
            _padCell.Width = h ? HPadW : double.NaN;
            // 抽屉内容：横向面板垂直居中；纵向保持顶部（随抽屉高度展开）
            _dsDrawerContent.VerticalAlignment = h ? VerticalAlignment.Center : VerticalAlignment.Top;
            _zcDrawerContent.VerticalAlignment = h ? VerticalAlignment.Center : VerticalAlignment.Top;
        }

        private void StyleSep(Border sep, bool h)
        {
            if (sep == null) return;
            sep.Height = h ? double.NaN : 1;
            sep.Width = h ? 1 : double.NaN;
            sep.Margin = h ? new Thickness(3, 10, 3, 10) : new Thickness(10, 3, 10, 3);
        }

        // v2.9.13 贴边行为：hide=吸附即半隐藏（默认，现状）；pin=仅吸附保持完整显示
        private bool DockAutoHide()
        {
            string s;
            try { s = _cfg["dock_action"]; } catch { s = "hide"; }
            return s != "pin";
        }

        private static readonly string PosFile = Path.Combine(SettingsData.ExeDir, "agent-hud.pos");

        // HDR 圆钮（渐变圆角方块 + 状态发光 + 缩放反馈 + 双击确认）
        private readonly Border _hdrBtn;
        private readonly TextBlock _label;
        private readonly SolidColorBrush _hdrFill;        // 非冻结，做颜色渐变动画
        private readonly DropShadowEffect _hdrGlow;
        private readonly ScaleTransform _hdrScale;
        private bool _hdrArmed;                            // 已单击待确认
        private readonly DispatcherTimer _armTimer;

        private readonly Grid _root;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _tuckTimer;
        private readonly DispatcherTimer _dataTimer;
        private readonly DispatcherTimer _panelHideTimer;
        private DispatcherTimer _posSaveTimer;   // v2.9.12：位置变化去抖落盘（关机时 Closed 不触发，不能只靠退出保存）

        // 图标行 + 抽屉
        private Ellipse _dsDot, _zcFiveDot, _zcWeekDot;
        private Grid _dsRow, _zcRow;
        private Border _sepTop, _sepMid;
        private FramePlayer _dfPlayer, _zcPlayer;
        private System.Diagnostics.Stopwatch _animClock;
        // v2.9.21 渲染看门狗计数器
        private int _wdRender, _wdLastRender, _wdFreeze;
        // v2.9.34 近期前台记录（无边框全屏鲁棒判定：覆盖显示器的窗口 10s 内当过前台即视同全屏）
        private readonly Dictionary<IntPtr, DateTime> _fgRecent = new Dictionary<IntPtr, DateTime>();
        private readonly List<IntPtr> _fgExpired = new List<IntPtr>();   // 过期键复用列表（300ms 一拍，稳态零分配）
        // v2.9.25 exe 替换看门狗：部署覆盖运行中的 exe 后自动重启拾取新版本
        private string _exePath;
        private DateTime _exeMtime; private long _exeLen;
        private DateTime _startAt = DateTime.Now;
        private bool _exeChanging; private DateTime _exeNewMtime; private long _exeNewLen;
        // v2.9.35 渲染订阅开关：藏起/贴边半隐藏时摘掉 CompositionTarget.Rendering，WPF 停止逐帧渲染（零 CPU）
        private bool _animOn;
        // v2.9.35 全屏让位期间暂存的确认请求（退出全屏后未超时的再弹）
        private readonly List<DropReq> _fsQueue = new List<DropReq>();
        private int _toastBusy;   // UIA 轮询互斥（上一轮未完不叠加）
        private readonly HashSet<string> _seenToastTexts = new HashSet<string>();
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lp);
        private FileSystemWatcher _eventWatcher;
        private DispatcherTimer _toastTimer;
        private readonly List<NotifyBubble> _bubbles = new List<NotifyBubble>();
        private readonly HashSet<string> _seenEventIds = new HashSet<string>();
        private Border _panel;
        private Grid _panelGrid;
        // v2.9.13 双朝向：共享 cell 重排进竖栈或横 bar（元素复用，事件委托不重建）
        private StackPanel _stackV, _stackH, _barH;
        private Grid _handleCell, _hdrCell;
        private Border _padCell, _padCell2;
        private string _currentSkin = "blur-dark";
        private Brush _sepBrush;
        private Border _handlePill;
        private readonly List<TextBlock> _ringCaptions = new List<TextBlock>();
        private bool _dfFrozen, _zcFrozen;   // 数据异常时定格，不瞎动
        private int _lastZcMood = -1;        // 额度分档迟滞用，防阈值附近反复横跳

        private Grid _dsDrawer, _zcDrawer;
        private StackPanel _dsDrawerContent, _zcDrawerContent;
        private TranslateTransform _dsSlide, _zcSlide;
        private TextBlock _dsBalanceText;
        private Ui.RingParts _zcFiveRing, _zcWeekRing;

        private WF.NotifyIcon _tray;
        private SettingsWindow _settings;

        private Dictionary<string, string> _cfg;
        private DsInfo _ds;
        private ZcInfo _zc;
        private DateTime _lastFetch = DateTime.MinValue;
        private int _fetchSeq;

        private bool _pinDs, _pinZc;         // 单击固定（两抽屉可同时固定）
        private string _hoverDrawer;         // 悬停中的行（null | "ds" | "zc"）
        private string _hoverOpened;         // 因悬停而展开的抽屉（离开后定时收回的对象）
        private bool _openDs, _openZc;       // 抽屉当前展开状态（固定或悬停都算展开）
        private bool _pendDs, _pendZc;   // 单击延迟固定：等待双击消歧（每角色独立，互不取消）
        private DispatcherTimer _pinTimerDs, _pinTimerZc;
        private bool _fsHidden;
        private int _fsStreak;         // v2.9.22 全屏判定防抖计数
        private bool _fsLastDetect;          // 前台全屏程序运行中，已自动让位
        private bool _fsUsedHide;        // 本次让位方式：true=整体隐藏 / false=缩边
        private bool _userHidden;        // 用户经托盘主动隐藏（全屏恢复时不打扰）
        private DispatcherTimer _fsTimer;

        private string _dock = "";       // "" | left | right | top | bottom
        private bool _tucked;
        private int _lastState = -99;
        private DateTime _downAt;

        public Dictionary<string, string> CurrentConfig { get { return _cfg; } }

        public Widget(EventWaitHandle showEvent)
        {
            Title = "Agent HUD";
            Width = 104; Height = ClosedH;   // 高度跟随抽屉开合伸缩，不留透明空底
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;   // 禁用系统贴边分屏放大（Aero Snap）
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;

            _cfg = SettingsData.Load();
            EventChannel.VoiceCue.VolumePercent = SettingsData.Num(_cfg, "voice_volume", 80);   // 启动即按 ini 音量播
            _panel = new Border
            {
                CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Top,   // 抽屉收起时面板贴顶，底部保持透明
            };
            StackPanel stack = new StackPanel();
            _stackV = stack;
            Grid panelGrid = new Grid();          // gloss 垫底，stack 在上
            _panel.Child = panelGrid;
            panelGrid.Children.Add(stack);
            _panelGrid = panelGrid;
            ApplySkin(_cfg);   // 复用已加载配置（原实现再 Load 一次：多读一遍 ini + 两次凭据管理器）
            _root = new Grid { Cursor = Cursors.Hand };
            _root.Children.Add(_panel);
            Content = _root;

            // ---- Home Indicator 把手：拖动 HUD（放 HDR 钮上方，iPhone 主屏指示条样式） ----
            Grid handle = new Grid { Height = 16, Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
            _handleCell = handle;
            _handlePill = new Border
            {
                Width = 46, Height = 5,
                CornerRadius = new CornerRadius(2.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            handle.Children.Add(_handlePill);
            handle.MouseLeftButtonDown += delegate
            {
                StopPosAnim();
                _downAt = DateTime.Now;
                double preX = Left, preY = Top;
                try { DragMove(); } catch { }
                double moved = Math.Abs(Left - preX) + Math.Abs(Top - preY);
                if (moved >= 4) UpdateDock(true);
            };

            // v2.9.12：位置落盘不再依赖 Closed——Windows 关机/重启/taskkill 时 Closed 不触发，
            // pos 文件停留在旧坐标，开机自启恢复错位。LocationChanged 去抖 500ms 即写。
            _posSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _posSaveTimer.Tick += delegate
            {
                _posSaveTimer.Stop();
                try { File.WriteAllText(PosFile, ((int)Left).ToString() + "," + ((int)Top).ToString()); } catch { }
            };
            LocationChanged += delegate { if (_posSaveTimer != null) { _posSaveTimer.Stop(); _posSaveTimer.Start(); } };
            stack.Children.Add(handle);

            // ---- HDR 圆钮（美化 + 双击确认防误触） ----
            Grid hdrArea = new Grid { Height = 76, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            _hdrCell = hdrArea;
            _hdrScale = new ScaleTransform(1, 1);
            _hdrFill = new SolidColorBrush(Color.FromArgb(0xFF, 0x35, 0x35, 0x35));
            _hdrGlow = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 0, Opacity = 0.25 };
            _hdrBtn = new Border
            {
                Width = 58, Height = 58,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(16),
                Background = _hdrFill,
                BorderBrush = Ui.Brush(0x55, 0xFF, 0xFF, 0xFF),
                BorderThickness = new Thickness(1),
                Effect = _hdrGlow,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = _hdrScale,
                IsHitTestVisible = false,
            };
            _label = new TextBlock
            {
                Text = "HDR",
                FontSize = 14.5,
                FontWeight = FontWeights.Bold,
                Foreground = Ui.Brush(0xFF, 0xEE, 0xEE, 0xEE),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            hdrArea.Children.Add(_hdrBtn);
            hdrArea.Children.Add(_label);
            hdrArea.MouseEnter += delegate { AnimateScale(1.07); };
            hdrArea.MouseLeave += delegate { AnimateScale(1.0); };
            hdrArea.MouseLeftButtonDown += delegate { OnHdrDown(); };
            stack.Children.Add(hdrArea);

            _sepTop = Sep();
            stack.Children.Add(_sepTop);

            // ---- DeepSeek 行 + 抽屉（show_ds=false 则整行不创建） ----
            bool showDs = SettingsData.Flag(_cfg, "show_ds");
            _dsRow = IconRow("ds");
            _dfPlayer = new FramePlayer("anim-df-", 74, "Icon.Dafeiyu.png");
            _dsDot = StatusDot(10);
            _dsDot.Margin = new Thickness(0, 0, 8, 4);
            _dsDot.HorizontalAlignment = HorizontalAlignment.Right;
            _dsDot.VerticalAlignment = VerticalAlignment.Bottom;
            _dsRow.Children.Add(_dfPlayer.Visual);
            _dsRow.Children.Add(_dsDot);
            _dsRow.ToolTip = "DeepSeek：悬停展开余额 · 单击固定 · 双击启动 DSH";
            stack.Children.Add(_dsRow);
            if (!showDs) _dsRow.Visibility = Visibility.Collapsed;
            _dsSlide = new TranslateTransform();
            _dsDrawerContent = new StackPanel { RenderTransform = _dsSlide, Opacity = 0 };
            _dsBalanceText = new TextBlock
            {
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = Ui.Brush(0xFF, 0xFF, 0xFF, 0xFF),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                IsHitTestVisible = false,
            };
            _dsDrawerContent.Children.Add(_dsBalanceText);
            _dsDrawer = new Grid { Height = 0, ClipToBounds = true, Background = Brushes.Transparent };
            _dsDrawer.Children.Add(_dsDrawerContent);
            _dsDrawer.MouseEnter += delegate { CancelPanelHide(); };
            _dsDrawer.MouseLeave += delegate { SchedulePanelHide(); };
            stack.Children.Add(_dsDrawer);

            _sepMid = Sep();
            stack.Children.Add(_sepMid);

            // ---- ZCode 行 + 抽屉（show_zc=false 则整行不创建） ----
            bool showZc = SettingsData.Flag(_cfg, "show_zc");
            _zcRow = IconRow("zc");
            _zcPlayer = new FramePlayer("anim-zc-", 74, "Icon.Zcode.png");
            _zcFiveDot = StatusDot(9);
            _zcWeekDot = StatusDot(9);
            _zcFiveDot.ToolTip = "5 小时额度";
            _zcWeekDot.ToolTip = "本周额度";
            StackPanel zcDots = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 7, 3),
            };
            zcDots.Children.Add(_zcFiveDot);
            zcDots.Children.Add(new Border { Height = 2 });
            zcDots.Children.Add(_zcWeekDot);
            _zcRow.Children.Add(_zcPlayer.Visual);
            _zcRow.Children.Add(zcDots);
            _zcRow.ToolTip = "GLM 订阅：悬停展开额度 · 单击固定 · 双击启动 ZCode";
            stack.Children.Add(_zcRow);
            if (!showZc) _zcRow.Visibility = Visibility.Collapsed;

            _zcSlide = new TranslateTransform();
            _zcDrawerContent = new StackPanel
            {
                RenderTransform = _zcSlide,
                Opacity = 0,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
            };
            StackPanel rings = new StackPanel { Orientation = Orientation.Horizontal };
            _zcFiveRing = Ui.MakeRing(34, 3.5, 10);
            _zcWeekRing = Ui.MakeRing(34, 3.5, 10);
            rings.Children.Add(RingMini(_zcFiveRing, "5时"));
            rings.Children.Add(new Border { Width = 5 });
            rings.Children.Add(RingMini(_zcWeekRing, "本周"));
            _zcDrawerContent.Children.Add(rings);
            _zcDrawer = new Grid { Height = 0, ClipToBounds = true, Background = Brushes.Transparent };
            _zcDrawer.Children.Add(_zcDrawerContent);
            _zcDrawer.MouseEnter += delegate { CancelPanelHide(); };
            _zcDrawer.MouseLeave += delegate { SchedulePanelHide(); };
            stack.Children.Add(_zcDrawer);

            Border pad = new Border { Height = 6, IsHitTestVisible = false };
            _padCell = pad;
            stack.Children.Add(pad);

            // v2.9.13 横向容器（初始不挂树，ArrangeOrientation 按朝向布置共享 cell）
            _barH = new StackPanel { Orientation = Orientation.Horizontal };
            _stackH = new StackPanel();
            _padCell2 = new Border { Height = 16, IsHitTestVisible = false };
            // 横向抽屉内容居中（竖向抽屉宽=窗宽，居中无副作用）
            _dsDrawerContent.HorizontalAlignment = HorizontalAlignment.Center;

            _pinTimerDs = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _pinTimerDs.Tick += delegate
            {
                _pinTimerDs.Stop();
                if (_pendDs) { _pendDs = false; TogglePin("ds"); }   // 双击路径会清挂起，这里不会误触
            };
            _pinTimerZc = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _pinTimerZc.Tick += delegate
            {
                _pinTimerZc.Stop();
                if (_pendZc) { _pendZc = false; TogglePin("zc"); }
            };
            _panelHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _panelHideTimer.Tick += delegate
            {
                _panelHideTimer.Stop();
                // 悬停展开且未固定的抽屉到点收回（_hoverDrawer 在 Leave 时已清空，用 _hoverOpened 判断）
                if (_hoverOpened != null && !_pinned(_hoverOpened)) AnimateDrawer(_hoverOpened, false);
                _hoverOpened = null;
            };

            _armTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _armTimer.Tick += delegate { DisarmHdr(); };   // 超时未确认自动还原，误触零代价

            ContextMenu menu = new ContextMenu();
            MenuItem miSettings = new MenuItem { Header = "设置…" };
            miSettings.Click += delegate { OpenSettings(); };
            menu.Items.Add(miSettings);
            MenuItem miIni = new MenuItem { Header = "数据配置" };
            miIni.Click += delegate { OpenIni(); };
            menu.Items.Add(miIni);
            MenuItem exit = new MenuItem { Header = "退出" };
            exit.Click += delegate { Close(); };
            menu.Items.Add(exit);
            ContextMenu = menu;

            try   // 恢复上次位置（含贴边半隐藏坐标）
            {
                if (File.Exists(PosFile))
                {
                    string[] p = File.ReadAllText(PosFile).Trim().Split(',');
                    Left = double.Parse(p[0]);
                    Top = double.Parse(p[1]);
                }
            }
            catch { }

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _pollTimer.Tick += delegate { UpdateVisual(false); };

            _tuckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _tuckTimer.Tick += delegate
            {
                _tuckTimer.Stop();
                if (_dock.Length > 0 && !_tucked && !_root.IsMouseOver && DockAutoHide()) SetDockState(_dock, true, true);   // 仅吸附模式不回缩
            };

            _dataTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _dataTimer.Tick += delegate
            {
                if (MockCycle) return;
                double mins = SettingsData.Num(_cfg, "refresh_minutes", 5);
                if ((DateTime.Now - _lastFetch).TotalMinutes >= mins) RefreshData();
            };

            MouseEnter += delegate
            {
                if (_dock.Length > 0)
                {
                    _tuckTimer.Stop();
                    if (_tucked) SetDockState(_dock, false, true);   // 悬停弹出
                }
                // 悬停展开必刷新（30 秒冷却防抖，防频繁悬停打爆 API）：主动查看时总是刚拉的数据；
                // 后台 _dataTimer 仍按 refresh_minutes 轮询兜底（RefreshData 同步推 _lastFetch，冷却天然生效）
                if (!MockCycle && (DateTime.Now - _lastFetch).TotalSeconds >= 30) RefreshData();
            };
            MouseLeave += delegate
            {
                if (_dock.Length > 0 && !_tucked) { _tuckTimer.Stop(); _tuckTimer.Start(); }   // 移开延迟缩回
            };
            StateChanged += delegate
            {
                if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;   // 兜底弹回
            };
            // v2.9.26 Per-Monitor V2：DPI 变化后重新贴边定位。v2.9.35：订阅挪进构造函数——原先写在 Start() 里，
            // 而 RunGui 先 Show() 后 Start()，事件早已触发，这个钩子从来没挂上过
            SourceInitialized += delegate
            {
                try
                {
                    IntPtr h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                    System.Windows.Interop.HwndSource.FromHwnd(h).AddHook(WndProcHook);
                    // v2.9.35：熄屏/锁屏感知——停 GIF 渲染省电，且让渲染看门狗在这段时间静默
                    Guid displayState = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");   // GUID_CONSOLE_DISPLAY_STATE
                    RegisterPowerSettingNotification(h, ref displayState, 0);
                    WTSRegisterSessionNotification(h, 0);
                }
                catch { }
            };
            Closed += delegate
            {
                _pollTimer.Stop();
                _dataTimer.Stop();
                _armTimer.Stop();
                if (_posSaveTimer != null) _posSaveTimer.Stop();   // 直接写终值，防去抖定时器随后覆盖
                if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
                try { File.WriteAllText(PosFile, ((int)Left).ToString() + "," + ((int)Top).ToString()); } catch { }
                // 显式释放单实例锁：互斥锁本要等进程退出才释放，那期间快速重启的新实例
                // 会拿不到锁（等锁 3 秒后静默退出）——表现为"闪退"。这里提前放锁，新实例即刻接班。
                try { Program._mutex.ReleaseMutex(); } catch { }
                Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            };

            ApplySkinColors(Skins.IsLight(_currentSkin));   // 启动时文本/把手反色补调
            SetupTray();
            PromoteTrayIcon();

            if (showEvent != null)
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        while (showEvent.WaitOne())
                        {
                            Dispatcher.BeginInvoke((Action)delegate
                            {
                                if (Visibility != Visibility.Visible) ToggleVisible();
                                else { Show(); WindowState = WindowState.Normal; }   // 已显示则带回前台
                            });
                        }
                    }
                    catch { }
                });
            }
        }

        // Win11 默认把新托盘图标收进隐藏区：写 IsPromoted 直接钉在任务栏上
        private void PromoteTrayIcon()
        {
            try
            {
                string exe = Assembly.GetExecutingAssembly().Location;
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Control Panel\\NotifyIconSettings", true))
                {
                    if (k == null) return;
                    foreach (string name in k.GetSubKeyNames())
                    {
                        using (Microsoft.Win32.RegistryKey sub = k.OpenSubKey(name, true))
                        {
                            object v = sub == null ? null : sub.GetValue("ExecutablePath");
                            if (v is string && string.Equals((string)v, exe, StringComparison.OrdinalIgnoreCase))
                            {
                                sub.SetValue("IsPromoted", 1, Microsoft.Win32.RegistryValueKind.DWord);
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        public void Start()
        {
            UpdateHeightNow();
            UpdateVisual(false);
            StartEventChannel();
            StartToastWatcher();
            if (MockCycle)
            {
                _mockMood = 0;
                ApplyMock();
                _mockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                _mockTimer.Tick += delegate { _mockMood = (_mockMood + 1) % 3; ApplyMock(); };
                _mockTimer.Start();
            }
            else RefreshData();
            // 前台全屏检测：窗口化全屏游戏/全屏视频铺满屏幕时按设置让位（系统只对真·独占全屏自动让位，无边框窗口需要自己检测）
            _fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };   // v2.9.33：300ms 让位响应（原 1s，全屏游戏首秒 HUD 仍压在画面上）
            _fsTimer.Tick += delegate { CheckForegroundFullscreen(); };
            _fsTimer.Start();

            // 粘性置顶：浏览器等窗口带残留置顶标志/前台提升时会盖住侧边栏。只在别的进程有可见窗口压在 HUD
            // 上方时才重申 TOPMOST（原实现无条件每 2 秒 SetWindowPos 一次，正常态白扰动 DWM）；同进程的
            // 设置页/气泡/tooltip 跳过（否则会把自家 tooltip 压到 HUD 底下）
            uint myPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;
            DispatcherTimer sticky = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            sticky.Tick += delegate
            {
                try
                {
                    if (_fsHidden || _userHidden) return;   // v2.9.33：全屏让位期间不向 DWM 重申 z-order（避免打断游戏翻转合成）
                    IntPtr h = new System.Windows.Interop.WindowInteropHelper(this).Handle, p = GetWindow(h, GW_HWNDPREV);
                    while (p != IntPtr.Zero)
                    {
                        uint pid; GetWindowThreadProcessId(p, out pid);
                        if (pid != myPid && IsWindowVisible(p)) { SetWindowPos(h, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE); break; }
                        p = GetWindow(p, GW_HWNDPREV);
                    }
                }
                catch { }
            };
            sticky.Start();

            // 帧动画：v2.9.23 起挂 CompositionTarget.Rendering（240Hz 下 Background 定时器会被 Render 队列饿死，
            // 实测 UI 心跳停 140-361ms=卡顿）。v2.9.35：订阅可摘——藏起/贴边半隐藏时 SetAnimPaused(true)
            _animClock = System.Diagnostics.Stopwatch.StartNew();
            SetAnimPaused(false);
            if (Ui.DebugLogEnabled)
            {   // 启动 25 秒后记一条内存画像（素材解码完成后），泄漏/基线分析用
                DispatcherTimer diag = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
                diag.Tick += delegate { diag.Stop(); Dbg(MemLine("startup+25s")); };
                diag.Start();
            }
            // v2.9.21 渲染看门狗自愈：UI 线程活着而渲染帧回调停跳 → 渲染线程被驱动挂死
            // （实战：nvlddmkm FECS 异常把渲染上下文拖死，画面定格、拖动"看不见动"，进程却健康）。
            // 连续 2 个检测窗（10s）无渲染帧 → 写 crash.log 并自重启
            _wdLastRender = -1;
            _exePath = Assembly.GetExecutingAssembly().Location;
            try { FileInfo xf0 = new FileInfo(_exePath); if (xf0.Exists) { _exeMtime = xf0.LastWriteTimeUtc; _exeLen = xf0.Length; } } catch { }
            // v2.9.33 内存纪律（10 分钟一次）：工作集 >100MB 才做 Gen2 回收 + 工作集回收——原实现无条件回收，
            // 常驻 40MB 时纯属徒增软缺页；回收放线程池，不卡 UI 帧
            DispatcherTimer trim = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
            trim.Tick += delegate
            {
                if (Environment.WorkingSet < 100L * 1024 * 1024) return;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                    SetProcessWorkingSetSize(new IntPtr(-1), new IntPtr(-1), new IntPtr(-1));
                    if (Ui.DebugLogEnabled) Dbg(MemLine("trim"));
                });
            };
            trim.Start();

            DispatcherTimer wd = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            wd.Tick += delegate
            {
                try
                {
                    // exe 替换检测：文件变化后连续两拍稳定（写完而非写一半）→ 重启拾取
                    if (_exePath != null && (DateTime.Now - _startAt).TotalSeconds > 60)
                    {
                        FileInfo xfi = new FileInfo(_exePath);
                        if (xfi.Exists)
                        {
                            bool xChanged = xfi.LastWriteTimeUtc != _exeMtime || xfi.Length != _exeLen;
                            if (xChanged)
                            {
                                if (_exeChanging && xfi.LastWriteTimeUtc == _exeNewMtime && xfi.Length == _exeNewLen)
                                {
                                    RestartSelf("EXE-UPDATE-WATCHDOG: exe 被替换且已写稳 → 自重启拾取新版本");
                                    return;
                                }
                                _exeChanging = true; _exeNewMtime = xfi.LastWriteTimeUtc; _exeNewLen = xfi.Length;
                            }
                            else { _exeChanging = false; _exeMtime = xfi.LastWriteTimeUtc; _exeLen = xfi.Length; }
                        }
                    }
                    // 渲染看门狗：动画订阅在挂才有帧回调可数（暂停态不算冻结）
                    if (!_animOn) { _wdFreeze = 0; _wdLastRender = _wdRender; return; }
                    if (_wdRender == _wdLastRender) _wdFreeze++; else _wdFreeze = 0;
                    _wdLastRender = _wdRender;
                    if (_wdFreeze >= 2)
                    {
                        _wdFreeze = 0;
                        RestartSelf("RENDER-WATCHDOG: 渲染帧回调停跳而 UI 线程存活（疑 GPU 驱动挂死渲染线程）");
                    }
                }
                catch { }
            };
            wd.Start();
            _pollTimer.Start();
            UpdateDock(false);   // 上次关闭时若贴边，启动即恢复半隐藏
            EnsureOnScreen();    // 上次位置落在已拔掉的显示器上 → 拉回主屏，否则 HUD "消失"
            UpdateAnimState();   // 启动即让位 / 贴边半隐藏 → 不渲染
        }

        // 渲染订阅开关。CompositionTarget.Rendering 只要有订阅者，WPF 就按刷新率逐帧渲染整个窗口；
        // 藏起（全屏让位/托盘隐藏）或贴边半隐藏（只露 12px 边条，角色像素完全不可见）时摘掉 → 空闲 CPU 归零
        private void SetAnimPaused(bool paused)
        {
            if (paused == !_animOn) return;
            if (paused) { CompositionTarget.Rendering -= OnRendering; _animOn = false; }
            else { CompositionTarget.Rendering += OnRendering; _animOn = true; _wdLastRender = _wdRender; }
        }

        private void UpdateAnimState() { SetAnimPaused(_fsHidden || _userHidden || _tucked || _displayOff || _sessionLocked || _cloaked); }

        private static string MemLine(string tag)
        {
            System.Diagnostics.Process p = System.Diagnostics.Process.GetCurrentProcess();
            return tag + " ws=" + (p.WorkingSet64 / 1048576) + "MB private=" + (p.PrivateMemorySize64 / 1048576) + "MB gc=" + (GC.GetTotalMemory(false) / 1048576) + "MB";
        }

        private void OnRendering(object sender, EventArgs e)
        {
            _wdRender++;
            int t = (int)_animClock.Elapsed.TotalMilliseconds;
            if (!_dfFrozen) _dfPlayer.Advance(t);   // Advance 内部按各自动画的循环时长取帧
            if (!_zcFrozen) _zcPlayer.Advance(t);
        }

        // v2.9.35 自愈重启。原实现在此调 Application.Current.Shutdown()——本程序没有 Application 对象，
        // 空引用被 catch 吞掉：旧进程不死，新进程每 5 秒被拉起一次又因拿不到互斥锁退出，看门狗形同虚设
        public void RestartSelf(string reason)
        {
            if (_restarting) return;
            _restarting = true;
            Program.LogErr("RESTART", reason);
            try { System.Diagnostics.Process.Start(_exePath ?? Assembly.GetExecutingAssembly().Location); }
            catch { _restarting = false; return; }
            // 兜底强杀：渲染通道已死时 Close() 可能卡住，2 秒后硬退（互斥锁变 abandoned，新实例等锁期内接管）
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(2000); try { System.Diagnostics.Process.GetCurrentProcess().Kill(); } catch { } });
            try { Close(); } catch { }
            try { Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); } catch { }
        }

        // 上次保存的位置与当前任何一块屏幕的工作区都不相交（外接屏已拔）→ 挪到主屏右侧
        private void EnsureOnScreen()
        {
            try
            {
                double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var me = new SD.Rectangle((int)(Left * dpi), (int)(Top * dpi), (int)(Width * dpi), (int)(Height * dpi));
                foreach (WF.Screen s in WF.Screen.AllScreens)
                    if (s.WorkingArea.IntersectsWith(me)) return;
                WF.Screen pri = WF.Screen.PrimaryScreen;
                Left = (pri.WorkingArea.Right - Width * dpi - 24) / dpi;
                Top = (pri.WorkingArea.Top + 120) / dpi;
            }
            catch { }
        }

        // ---------- 系统 toast 监听：DSH/ZCode Desktop 的通知 → 角色气泡镜像 ----------
        // DSH Desktop 与 ZCode Desktop 的完成/失败类事件都会发 Windows toast；
        // 监听 CoreWindow 新窗口 → UIA 提取文本 → 按来源分发到对应角色。
        // 这是"镜像"而非"拦截"：系统 toast 本身仍会出现（几秒后自动收进通知中心）。
        private void StartToastWatcher()
        {
            if (!SettingsData.Flag(_cfg, "watch_toasts")) return;
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            // UIA 枚举放线程池（FindAll 30-200ms，在 UI 线程上跑就是 GIF 周期性卡一下的元凶）；只有新文本回 UI 线程。
            // 全屏让位期间不轮询（气泡本来就不会弹），上一轮未完不叠加
            _toastTimer.Tick += delegate
            {
                if (_fsHidden || Interlocked.CompareExchange(ref _toastBusy, 1, 0) != 0) return;
                ThreadPool.QueueUserWorkItem(delegate { try { PollToasts(); } finally { Interlocked.Exchange(ref _toastBusy, 0); } });
            };
            _toastTimer.Start();
        }

        private static bool IsToastWindow(IntPtr hwnd)
        {
            StringBuilder cls = new StringBuilder(64);
            GetClassName(hwnd, cls, 64);
            return cls.ToString() == "Windows.UI.Core.CoreWindow";
        }

        // 通知尺寸启发（v2.9.35）：toast 宽约 360 DIP（150% 缩放 ≈ 540px），高 60-600px。设置/计算器/开始菜单等
        // 大 CoreWindow 一律不动 UIA——原先对每个可见 CoreWindow 都 FindAll(Descendants)，任何 UWP 窗口开着
        // 就被整棵无障碍树遍历（每 1.2 秒一次），是空闲 CPU 与私有内存的主要来源
        private static bool ToastSized(IntPtr hwnd)
        {
            RECT r;
            if (!GetWindowRect(hwnd, out r)) return false;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            return r.Left > -20000 && w >= 240 && w <= 600 && h >= 60 && h <= 600;
        }

        private void PollToasts()
        {
            try
            {
                EnumWindows(delegate(IntPtr h, IntPtr lp)
                {
                    if (!IsWindowVisible(h) || !IsToastWindow(h) || !ToastSized(h)) return true;
                    string text = ToastText(h);
                    if (string.IsNullOrEmpty(text) || text.Length < 6) return true;
                    lock (_seenToastTexts)
                    {
                        if (_seenToastTexts.Contains(text)) return true;
                        _seenToastTexts.Add(text);
                        if (_seenToastTexts.Count > 256) _seenToastTexts.Clear();
                    }
                    Dispatcher.BeginInvoke((Action)delegate { RouteToast(text); }, DispatcherPriority.Background);
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        // 先读窗口自身 UIA Name（1 次跨进程调用）；不足 6 字才走子树，且用 CacheRequest 把子节点 Name
        // 随 FindAll 一次批量取回，不再每个节点一次跨进程往返
        private string ToastText(IntPtr hwnd)
        {
            try
            {
                SA.AutomationElement ae = SA.AutomationElement.FromHandle(hwnd);
                if (ae == null) return null;
                string name = ae.Current.Name;
                if (!string.IsNullOrEmpty(name) && name.Length >= 6) return name;
                StringBuilder sb = new StringBuilder();
                SA.CacheRequest cr = new SA.CacheRequest();
                cr.Add(SA.AutomationElement.NameProperty);
                cr.TreeScope = SA.TreeScope.Element;
                using (cr.Activate())
                {
                    var kids = ae.FindAll(SA.TreeScope.Descendants, SA.Condition.TrueCondition);
                    foreach (SA.AutomationElement k in kids)
                    {
                        string t = k.Cached.Name;
                        if (!string.IsNullOrEmpty(t)) sb.Append(t).Append('。');
                    }
                }
                return sb.Length > 0 ? sb.ToString() : null;
            }
            catch { return null; }
        }

        private void RouteToast(string text)
        {
            try
            {
                if (_fsHidden) return;   // 全屏让位期间不弹镜像气泡
                // 来源判定：应用显示名通常在 toast 文本头部
                string app = null;
                if (text.IndexOf("DSH", StringComparison.OrdinalIgnoreCase) >= 0) app = "dsh";
                else if (text.IndexOf("ZCode", StringComparison.OrdinalIgnoreCase) >= 0) app = "zcode";
                if (app == null) return;   // 非 DSH/ZCode 的系统通知不接管
                // 文案结构（Win11 toast 的 UIA Name）：「应用名, 标题。正文」或「标题。正文」
                string rest = text;
                int comma = text.IndexOf('，');
                if (comma < 0) comma = text.IndexOf(',');
                if (comma >= 0 && comma < 30) rest = text.Substring(comma + 1).TrimStart(' ', ',');
                string title = rest, body = "";
                int dot = rest.IndexOf('。');
                if (dot > 0 && dot < 40) { title = rest.Substring(0, dot).Trim(); body = rest.Substring(dot + 1).Trim(); }
                ShowEventBubble("toast" + DateTime.Now.Ticks.ToString("x") + app, app, "notify", title, body, null, 8);
            }
            catch (Exception ex) { Program.LogErr("TOAST", ex.Message); }
        }

        // ---------- 事件通道：drop 目录监听 → 角色气泡 ----------
        private void StartEventChannel()
        {
            Dbg("StartEventChannel: drop=" + EventChannel.DropDir());
            try
            {
                EventChannel.EnsureDirs();
                EventChannel.CleanupOld();
                // v2.9.3：不设 filter——DSH 原子写是同目录 rename（.tmp → .json），FSW 对 rename 触发
                // 的是 Renamed 而非 Created；带 filter 时 .tmp 阶段无事件、落地事件可能被按名过滤。
                // Created/Renamed/Changed 全收，QueueEventFile 内按扩展名分拣（.tmp 由 rename 落地接手）。
                _eventWatcher = new FileSystemWatcher(EventChannel.DropDir())
                {
                    EnableRaisingEvents = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.FileName,
                    InternalBufferSize = 64 * 1024,   // 默认 8KB 溢出会静默丢事件
                };
                _eventWatcher.Created += delegate(object s, FileSystemEventArgs e) { QueueEventFile(e.FullPath); };
                _eventWatcher.Renamed += delegate(object s, RenamedEventArgs e)
                {
                    Dbg("FSW Renamed: " + e.OldFullPath + " -> " + e.FullPath);
                    QueueEventFile(e.FullPath);
                };
                _eventWatcher.Changed += delegate(object s, FileSystemEventArgs e)
                {
                    // 写入方占用超过重试窗口时，Created 已被搁置——Changed 给它第二次机会（幂等去重）
                    QueueEventFile(e.FullPath);
                };
                _eventWatcher.Error += delegate
                {
                    // 缓冲溢出：重建监听，防永久失聪
                    try
                    {
                        _eventWatcher.EnableRaisingEvents = false;
                        _eventWatcher.Dispose();
                        Dispatcher.BeginInvoke((Action)delegate { StartEventChannel(); }, DispatcherPriority.Background);
                    }
                    catch { }
                };
                // 启动时扫描 drop 目录里已有的未消费请求（FSW 只检测启动后的新文件）
                foreach (string f in Directory.GetFiles(EventChannel.DropDir(), "*.json"))
                    QueueEventFile(f);
            }
            catch { }
        }

        // 事件分拣：只处理落地为 .json 的文件；.tmp 是原子写中间态，rename 落地时由 Renamed 接手
        private void QueueEventFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)) return;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    DropReq evt = TryConsumeDropFile(path);
                    if (evt == null) return;
                    Dispatcher.BeginInvoke((Action)delegate { HandleEventFile(evt); }, DispatcherPriority.Background);
                });
            }
            catch { }
        }

        private class DropReq
        {
            public string Id, App, Kind, Title, Body;
            public string[] Buttons;
            public int TimeoutSec;
            public DateTime ReceivedAt;
        }

        // 后台线程调用：读+解析重试，解析成功才删文件。返回 null = 放弃（文件保留，等下一个事件再试）。
        // 此前「先删后验」：Created 早于 writer 完成时读到空串也当成功 → 文件被删且静默丢弃（联调实验 3-4 元凶）。
        private DropReq TryConsumeDropFile(string path)
        {
            JavaScriptSerializer js = new JavaScriptSerializer();
            for (int i = 0; i < 8; i++)
            {
                IDictionary<string, object> d = null;
                try { d = js.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as IDictionary<string, object>; }
                catch { d = null; }
                if (d != null)
                {
                    // 防路径注入：id 只允许 32 位十六进制（本系统生成的 GUID-N 格式）；非本协议文件不动
                    string id = d.ContainsKey("id") ? (d["id"] + "") : null;
                    if (id == null || !System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9a-f]{32}$")) return null;
                    // 残留再投递守卫：resp 已存在 = 该请求早已裁决（-confirm 已回传 / HUD 重启后启动扫描重捡）
                    // → 不再弹（防鬼气泡），按垃圾清理
                    try { if (File.Exists(Path.Combine(EventChannel.RespDir(), id + ".json"))) { File.Delete(path); return null; } }
                    catch { }
                    lock (_seenEventIds)
                    {
                        if (_seenEventIds.Contains(id)) return null;   // 重复事件（Changed 重放）：confirm 文件必须存活（见下），一律不删
                        _seenEventIds.Add(id);
                        if (_seenEventIds.Count > 1024) _seenEventIds.Clear();
                    }
                    string app = d.ContainsKey("app") ? (d["app"] + "") : "zcode";
                    string kind = d.ContainsKey("kind") ? (d["kind"] + "") : "notify";
                    string title = d.ContainsKey("title") ? (d["title"] + "") : "通知";
                    string body = d.ContainsKey("body") ? (d["body"] + "") : "";
                    string[] buttons = null;
                    if (kind == "confirm" && d.ContainsKey("buttons"))
                    {
                        var arr = d["buttons"] as IEnumerable<object>;
                        if (arr != null)
                        {
                            List<string> bl = new List<string>();
                            foreach (object o in arr) bl.Add(o + "");
                            buttons = bl.ToArray();
                        }
                        if (buttons == null || buttons.Length == 0) buttons = new string[] { "允许", "拒绝" };
                    }
                    int timeoutSec = 120;
                    if (d.ContainsKey("timeout"))
                    {
                        double t;
                        if (double.TryParse(d["timeout"] + "", out t) && t > 0) timeoutSec = (int)t;
                    }
                    // 解析成功才算消费。confirm 文件不删：dropWatch 靠「文件被对方收走」识别原生先裁决
                    // （HANDOFF-DSH §3.4）——自己删了信号就没了，且首个 tick 会立刻误关气泡；
                    // 文件由 DSH 侧 cleanupRequest / resp 守卫 / 10 分钟兜底清理收尾。notify 等其他 kind 照旧即删。
                    if (kind != "confirm") { try { File.Delete(path); } catch { } }
                    Dbg("consume drop id=" + id + " app=" + app + " kind=" + kind + " try=" + i);
                    return new DropReq { Id = id, App = app, Kind = kind, Title = title, Body = body, Buttons = buttons, TimeoutSec = timeoutSec };
                }
                Thread.Sleep(150);   // 读失败/空串/半截 JSON：writer 大概率仍在写，稍等重试
            }
            Dbg("consume drop giveup (keep file): " + path);
            return null;
        }

        // UI 线程：消费已解析的请求 → 气泡
        private void HandleEventFile(DropReq evt)
        {
            try
            {
                if (evt == null) return;
                if (_fsHidden)
                {
                    // v2.9.35 全屏让位期间不弹任何气泡（置顶 Popup 压在全屏应用上会打断独立翻转/RTX HDR）：
                    // notify 丢弃；confirm 暂存，退出全屏后未超时的再弹
                    if (evt.Kind == "confirm") { evt.ReceivedAt = DateTime.Now; _fsQueue.Add(evt); }
                    return;
                }
                ShowEventBubble(evt.Id, evt.App, evt.Kind, evt.Title, evt.Body, evt.Buttons, evt.TimeoutSec);
            }
            catch (Exception ex) { Program.LogErr("EVENT", ex.Message); }
        }

        // 退出全屏：把暂存的确认请求按剩余时限补弹
        private void FlushFsQueue()
        {
            if (_fsQueue.Count == 0) return;
            List<DropReq> q = new List<DropReq>(_fsQueue);
            _fsQueue.Clear();
            foreach (DropReq e in q)
            {
                int remain = e.TimeoutSec - (int)(DateTime.Now - e.ReceivedAt).TotalSeconds;
                if (remain > 5) ShowEventBubble(e.Id, e.App, e.Kind, e.Title, e.Body, e.Buttons, remain);   // 气泡倒计时用剩余时限
            }
        }

        private void ShowEventBubble(string id, string app, string kind, string title, string body, string[] buttons, int timeoutSec)
        {
            if (kind != "confirm" && _fsHidden) return;   // 全屏让位期间通知类气泡静默
            // 清理已关闭的气泡
            for (int i = _bubbles.Count - 1; i >= 0; i--) if (!_bubbles[i].Visible) _bubbles.RemoveAt(i);
            // 上限 3 个：多余的先关最老的
            while (_bubbles.Count(b => b.Visible) >= 3)
            {
                NotifyBubble oldest = _bubbles.FirstOrDefault(b => b.Visible);
                if (oldest == null) break;
                oldest.Close();
            }
            bool lightSkin = Skins.IsLight(_currentSkin);
            // 气泡用皮肤色调但固定较高不透明度（可读性优先，不跟随面板的半透蒙版）
            Brush bubbleBrush = lightSkin
                ? Ui.Brush(0xE8, 0xFA, 0xFB, 0xFE)    // 白毛/Dock：亮雾面
                : Ui.Brush(0xE8, 0x2A, 0x2A, 0x2E);   // 黑毛：暗雾面
            bubbleBrush.Freeze();
            bool darkText = lightSkin;
            NotifyBubble nb = new NotifyBubble(id, app, kind, title, body, buttons, timeoutSec, bubbleBrush, darkText);
            nb.Restyle(bubbleBrush, darkText);   // 补按钮配色
            nb.Closed += delegate { _bubbles.Remove(nb); };
            nb.ButtonClick += delegate(NotifyBubble b, string label)
            {
                EventChannel.WriteResponse(b.Id, label, false);
                b.Close();
            };
            _bubbles.Add(nb);
            // 确认超时：写超时响应并关闭；同时轮询 drop 文件（被 DSH 原生收走则提前收摊）
            if (kind == "confirm")
            {
                var nbRef = nb;
                var toTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(5, timeoutSec)) };
                toTimer.Tick += delegate
                {
                    toTimer.Stop();
                    if (nbRef.Visible && _bubbles.Contains(nbRef))
                    {
                        EventChannel.WriteResponse(nbRef.Id, null, true);
                        nbRef.Close();
                    }
                };
                toTimer.Start();
                // drop 文件监视：每 500ms 检查请求文件是否还在（DSH 原生先裁决 → 对方删走）
                var dropWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                dropWatch.Tick += delegate
                {
                    if (!nbRef.Visible || !_bubbles.Contains(nbRef)) { dropWatch.Stop(); return; }
                    if (EventChannel.IsDropFileGone(nbRef.Id))
                    {
                        dropWatch.Stop();
                        nbRef.Close();   // 对方已裁决，收摊气泡
                    }
                };
                dropWatch.Start();
            }
            // 定位：方向自适应（贴左→右弹，贴右→左弹，贴上/下→右弹，悬浮→空间大的一侧）+ 手动设置兜底
            string dirSetting;
            try { dirSetting = _cfg["bubble_dir"]; } catch { dirSetting = "auto"; }
            double dpi = 1.0;
            try { dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }
            Rect wa;   // 多显示器：以虚拟桌面为钳位范围（物理像素按窗口 DPI 折算 DIP）
            try
            {
                var vs = WF.SystemInformation.VirtualScreen;
                wa = new Rect(vs.Left / dpi, vs.Top / dpi, vs.Width / dpi, vs.Height / dpi);
            }
            catch { wa = SystemParameters.WorkArea; }
            bool toRight;
            if (dirSetting == "right") toRight = true;
            else if (dirSetting == "left") toRight = false;
            else if (_dock == "right") toRight = false;
            else if (_dock.Length > 0) toRight = true;   // v2.9.15：横向 HUD 气泡统一向右弹
            else toRight = Left + Width / 2 < wa.Left + wa.Width / 2;
            bool leftSide = !toRight;
            // 气泡顶边 = 角色行上方的分割线，尾巴垂直锚定角色行中心
            double headY = Top + 90, top = headY - 50;
            try
            {
                Grid row = app == "dsh" ? _dsRow : _zcRow;
                Border sep = app == "dsh" ? _sepTop : _sepMid;
                top = sep.PointToScreen(new Point(0, 0)).Y / dpi;
                headY = row.PointToScreen(new Point(row.ActualWidth / 2, row.ActualHeight / 2)).Y / dpi;
            }
            catch { }
            if (top < wa.Top + 4) top = wa.Top + 4;
            Dbg("bubble: id=" + id + " leftSide=" + leftSide + " top=" + (int)top);
            nb.OpenAt(leftSide ? Left - 4 : Left + Width + 4, headY, leftSide ? "right" : "left", top);
            // v2.9.8：人声提示音——按角色分流（dsh→大肥鱼 / 其他→狐狸娘），异步不阻塞 -confirm 回传
            try { if (SettingsData.Flag(_cfg, "voice_on")) EventChannel.VoiceCue.Play(app); } catch { }
        }

        private void DismissAllBubbles()
        {
            foreach (NotifyBubble b in _bubbles.ToList()) if (b.Kind != "confirm") b.Close();
        }

        // ---------- 托盘 ----------
        private void SetupTray()
        {
            try
            {
                _tray = new WF.NotifyIcon();
                _tray.Icon = SD.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
                _tray.Text = "Agent HUD · HDR 开关 + DeepSeek + GLM";
                _tray.Visible = SettingsData.Flag(_cfg, "show_tray");

                WF.ContextMenuStrip menu = new WF.ContextMenuStrip();
                menu.Items.Add("显示 / 隐藏侧边栏", null, (EventHandler)delegate { ToggleVisible(); });
                menu.Items.Add("设置…", null, (EventHandler)delegate { OpenSettings(); });
                menu.Items.Add("数据配置", null, (EventHandler)delegate { OpenIni(); });
                menu.Items.Add(new WF.ToolStripSeparator());
                menu.Items.Add("退出", null, (EventHandler)delegate { Close(); });
                _tray.ContextMenuStrip = menu;
                _tray.MouseUp += delegate(object sender, WF.MouseEventArgs e)
                {
                    // 左键只把窗口亮出来（含带回前台）；藏窗口走右键菜单，防止误点后找不到
                    if (e.Button != WF.MouseButtons.Left) return;
                    if (Visibility != Visibility.Visible) ToggleVisible();
                    else { Show(); WindowState = WindowState.Normal; }
                };
            }
            catch { _tray = null; }
        }

        private void ToggleVisible()
        {
            if (Visibility == Visibility.Visible) { CloseDrawersAndUnpin(); DismissAllBubbles(); _userHidden = true; Visibility = Visibility.Hidden; }
            else { _userHidden = false; Visibility = Visibility.Visible; UpdateDock(false); }
            UpdateAnimState();
        }

        public void OpenIni()
        {
            try
            {
                if (!File.Exists(SettingsData.IniPath)) SettingsData.Save(SettingsData.Load());
                System.Diagnostics.Process.Start("notepad.exe", SettingsData.IniPath);
            }
            catch { }
        }

        public void OpenSettings()
        {
            if (_settings != null && _settings.IsLoaded) { _settings.Activate(); return; }
            try { _settings = new SettingsWindow(this); _settings.Show(); }
            catch (Exception ex)
            {
                // 设置页构造失败（v2.9.18 的 XamlParseException 就是这样闪退的）——留在 HUD 里报错
                _settings = null;
                Program.LogErr("SETTINGS", ex.ToString());
                try { MessageBox.Show(this, "设置页打开失败：" + ex.Message + "\n详情见 crash.log", "Agent HUD", MessageBoxButton.OK, MessageBoxImage.Warning); } catch { }
            }
        }

        // 应用面板皮肤（设置保存时即时切换）
        public void ApplySkin(Dictionary<string, string> cfg)
        {
            string skin;
            try { skin = cfg["skin"]; } catch { skin = "dark"; }
            if (skin != "blur-dark" && skin != "blur-light" && skin != "dock") skin = "blur-dark";
            _currentSkin = skin;
            bool light = Skins.IsLight(skin);
            bool isDock = skin == "dock";
            // 纯透明蒙版（DeskGo 同款）：壁纸清晰直透，只轻微压暗不发白
            // 清透/标准/深邃 → 白毛 0x18/0x28/0x3C 暗纱（ DeskGo 式轻微压暗），黑毛 0x70/0x8C/0xA8
            byte va;
            try { va = Convert.ToByte(cfg["blur_veil"], 16); }
            catch { va = 0x30; }
            if (isDock) _panel.Background = Ui.Brush(0xA2, 0xF6, 0xF7, 0xFA);   // Dock：亮雾面
            else if (light) _panel.Background = Ui.Brush(va, 0x0E, 0x10, 0x14);
            else _panel.Background = Ui.Brush((byte)Math.Min(255, va + 0x50), 0x10, 0x12, 0x16);
            _panel.BorderBrush = isDock ? Ui.Brush(0x5C, 0xFF, 0xFF, 0xFF)
                : light ? Ui.Brush(0x4D, 0x00, 0x00, 0x00) : Ui.Brush(0x44, 0xFF, 0xFF, 0xFF);
            // 投影已移除：窗口边界即面板边界，DropShadow 会被裁切成四角暗晕
            _panel.CornerRadius = new CornerRadius(24);
            _panel.Margin = new Thickness(0);
            _panel.VerticalAlignment = VerticalAlignment.Top;
            // 分隔线随皮肤：白毛黑线，黑毛白线
            _sepBrush = light ? Ui.Brush(0x59, 0x00, 0x00, 0x00) : Ui.Brush(0x5C, 0xFF, 0xFF, 0xFF);   // v2.9.32：分割线提亮（原 0x40/0x26 太淡不显眼）
            if (_sepTop != null) _sepTop.Background = _sepBrush;
            if (_sepMid != null) _sepMid.Background = _sepBrush;
            ApplySkinColors(light);
            // 已弹出的气泡跟着换肤（气泡底 = 面板色加浓一档）
            Color cc = ((SolidColorBrush)_panel.Background).Color;
            Brush bb = new SolidColorBrush(Color.FromArgb((byte)Math.Min(255, cc.A + 0x40), cc.R, cc.G, cc.B));
            bb.Freeze();
            foreach (NotifyBubble b in _bubbles.ToList()) b.Restyle(bb, light);
        }

        // 把手/文本反色：皮肤应用与启动时都要调（启动时 ApplySkin 先于文本创建，需补调）
        private void ApplySkinColors(bool light)
        {
            if (_handlePill != null) _handlePill.Background = light ? Ui.Brush(0x66, 0x10, 0x10, 0x14) : Ui.Brush(0x99, 0xFF, 0xFF, 0xFF);   // v2.9.32：拖拽条提亮（与分割线同批）
            if (_dsBalanceText != null) _dsBalanceText.Foreground = light ? Ui.Brush(0xE0, 0x14, 0x16, 0x1C) : Ui.Brush(0xFF, 0xF4, 0xF6, 0xFA);
            foreach (TextBlock cap in _ringCaptions)
                cap.Foreground = light ? Ui.Brush(0x8C, 0x10, 0x10, 0x14) : Ui.Brush(0x99, 0xFF, 0xFF, 0xFF);
        }

        // 设置页实时预览：把改动立即套到 HUD（不落盘）
        public void ApplyPreview(Dictionary<string, string> d)
        {
            _cfg = new Dictionary<string, string>(d);
            EventChannel.VoiceCue.VolumePercent = SettingsData.Num(_cfg, "voice_volume", 80);   // 音量滑条即时生效
            ApplySkin(_cfg);
            bool showTray = SettingsData.Flag(_cfg, "show_tray");
            if (_tray != null) _tray.Visible = showTray;
            bool ds = SettingsData.Flag(_cfg, "show_ds"), zc = SettingsData.Flag(_cfg, "show_zc");
            if (_dsRow != null) _dsRow.Visibility = ds ? Visibility.Visible : Visibility.Collapsed;
            if (_zcRow != null) _zcRow.Visibility = zc ? Visibility.Visible : Visibility.Collapsed;
            if (_sepMid != null) _sepMid.Visibility = (ds && zc) ? Visibility.Visible : Visibility.Collapsed;
            if (_sepTop != null) _sepTop.Visibility = ds ? Visibility.Visible : Visibility.Collapsed;
            EnsureLayout();   // v2.9.13：布局方向预览即时生效
            UpdateHeightNow();
            if (_dock.Length > 0 && !_fsHidden) SetDockState(_dock, DockAutoHide(), true);   // 贴边行为预览即时生效（隐藏/展开）
            if (_ds != null || _zc != null) ApplyData();   // 分档变了立刻用现有数据重画
        }

        // 设置保存后：重读配置、同步托盘/角色可见性、立刻刷新数据
        public void ApplyConfigChanged()
        {
            _cfg = SettingsData.Load();
            ApplySkin(_cfg);
            if (_tray != null) _tray.Visible = SettingsData.Flag(_cfg, "show_tray");
            if (_dfPlayer != null) _dfPlayer.Reload();
            if (_zcPlayer != null) _zcPlayer.Reload();
            if (_dsRow != null) _dsRow.Visibility = SettingsData.Flag(_cfg, "show_ds") ? Visibility.Visible : Visibility.Collapsed;
            if (_zcRow != null) _zcRow.Visibility = SettingsData.Flag(_cfg, "show_zc") ? Visibility.Visible : Visibility.Collapsed;
            if (_sepMid != null) _sepMid.Visibility = (_dsRow != null && _dsRow.Visibility == Visibility.Visible && _zcRow != null && _zcRow.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
            if (_sepTop != null) _sepTop.Visibility = (_dsRow != null && _dsRow.Visibility == Visibility.Visible && SettingsData.Flag(_cfg, "show_ds")) ? Visibility.Visible : Visibility.Collapsed;
            EnsureLayout();
            UpdateHeightNow();
            RefreshData();
        }

        // ---------- 抽屉（角色下方原位滑出） ----------
        public void CancelPanelHide() { _panelHideTimer.Stop(); }
        public void SchedulePanelHide()
        {
            _panelHideTimer.Stop();
            _panelHideTimer.Start();
        }

        private Grid IconRow(string sec)
        {
            Grid g = new Grid
            {
                Height = 76,
                Background = Brushes.Transparent,   // 保证空隙也能命中
                Cursor = Cursors.Hand,
                ClipToBounds = true,                // v2.9.28：角色任何越界呈现裁进槽内，杜绝「突然变大」出框
            };
            g.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs me) { OnRowDown(sec, me.ClickCount >= 2); };
            g.MouseEnter += delegate { HoverDrawer(sec); };
            g.MouseLeave += delegate { LeaveDrawer(sec); };
            return g;
        }

        private void HoverDrawer(string sec)
        {
            if (!SettingsData.Flag(_cfg, "hover_details")) return;
            bool pinned = sec == "ds" ? _pinDs : _pinZc;
            if (pinned) return;                          // 已固定的抽屉常开
            _hoverDrawer = sec;
            CancelPanelHide();
            // 悬停展开另一个时，收起之前悬停展开且未固定的那个
            if (_hoverOpened != null && _hoverOpened != sec && !_pinned(_hoverOpened))
                AnimateDrawer(_hoverOpened, false);
            bool open = sec == "ds" ? _openDs : _openZc;
            if (!open) { AnimateDrawer(sec, true); _hoverOpened = sec; }
        }

        private void LeaveDrawer(string sec)
        {
            if (_hoverDrawer == sec) _hoverDrawer = null;
            bool pending = sec == "ds" ? _pendDs : _pendZc;
            if (pending) return;   // 单击挂起期间：pin 定时器会固定它，不排入收起（防开合闪烁）
            bool pinned = sec == "ds" ? _pinDs : _pinZc;
            if (!pinned) SchedulePanelHide();
        }

        private bool _pinned(string sec) { return sec == "ds" ? _pinDs : _pinZc; }

        private void OnRowDown(string sec, bool isDouble)
        {
            OnRowDownCore(sec, isDouble);
        }

        private void OnRowDownCore(string sec, bool isDouble)
        {
            StopPosAnim();
            _downAt = DateTime.Now;
            double preX = Left, preY = Top;
            try { DragMove(); } catch { }
            double moved = Math.Abs(Left - preX) + Math.Abs(Top - preY);
            if (moved < 4 && (DateTime.Now - _downAt).TotalMilliseconds < 1500)
            {
                if (_tucked) { SetDockState(_dock, false, true); return; }   // 半隐藏首击只唤醒
                if (isDouble)
                {
                    // 双击：启动对应程序，取消本角色的挂起
                    if (sec == "ds") { _pendDs = false; _pinTimerDs.Stop(); }
                    else { _pendZc = false; _pinTimerZc.Stop(); }
                    LaunchFor(sec);
                }
                else
                {
                    // 单击延迟 350ms 固定：期间出现第二次点击则按双击处理
                    if (sec == "ds") { _pendDs = true; _pinTimerDs.Stop(); _pinTimerDs.Start(); }
                    else { _pendZc = true; _pinTimerZc.Stop(); _pinTimerZc.Start(); }
                }
            }
            else UpdateDock(true);
        }

        private void LaunchFor(string sec)
        {
            try
            {
                string key = sec == "ds" ? "launch_dsh" : "launch_zcode";
                string path = _cfg[key];
                if (path.Length == 0)
                {
                    OpenSettings();   // 未配置 → 引导到设置页
                    return;
                }
                var psi = new System.Diagnostics.ProcessStartInfo(path)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(path.Length > 0 ? path : ".") ?? ".",
                };
                System.Diagnostics.Process.Start(psi);
            }
            catch { }
        }

        // ---------- 前台全屏让位 ----------
        // 启动即让位：返回 true = 前台已是铺满屏幕的应用，句柄建好但保持隐藏（从不 Show，游戏画面上零闪现）
        public bool HideIfFullscreenAtStartup()
        {
            try
            {
                if (_cfg["fullscreen_action"] == "none") return false;
                IntPtr me = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
                var b = WF.Screen.FromHandle(me).Bounds;
                IntPtr fg = GetForegroundWindow();
                if (fg == IntPtr.Zero || !WindowCoversMonitor(fg, b, me)) return false;
                _fsHidden = true; _fsUsedHide = true; _fsLastDetect = true; _fsStreak = 0;
                Topmost = false;
                Visibility = Visibility.Hidden;
                return true;
            }
            catch { return false; }
        }

        private void CheckForegroundFullscreen()
        {
            string action;
            try { action = _cfg["fullscreen_action"]; } catch { action = "hide"; }
            if (action == "none") { RestoreFromFullscreen(); return; }

            bool fs = false;
            DateTime now = DateTime.Now;
            try
            {
                IntPtr me = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var b = WF.Screen.FromHandle(me).Bounds;   // HUD 所在显示器（物理 px）
                // HUD 自己被切到别的虚拟桌面（DWM cloaked）→ 画面无人看，停渲染且看门狗静默
                int selfCloak;
                bool cloaked = DwmGetWindowAttribute(me, 14, out selfCloak, 4) == 0 && selfCloak != 0;
                if (cloaked != _cloaked) { _cloaked = cloaked; UpdateAnimState(); }
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero && WindowCoversMonitor(fg, b, me)) _fgRecent[fg] = now;   // 覆盖显示器的窗口记入「近期前台」
                // v2.9.34：窗口化全屏鲁棒判定——无边框游戏丢焦点（弹通知/切小窗）后仍铺满屏幕，
                // 10 秒内当过前台的覆盖窗口视同全屏在位；聚焦抖动不再翻转让位状态
                foreach (var kv in _fgRecent)
                    if (kv.Key != me && (now - kv.Value).TotalSeconds <= 10 && WindowCoversMonitor(kv.Key, b, me)) { fs = true; break; }
            }
            catch { }
            // 过期清理（复用列表，稳态零分配）
            _fgExpired.Clear();
            foreach (var kv in _fgRecent) if ((now - kv.Value).TotalSeconds > 12) _fgExpired.Add(kv.Key);
            foreach (IntPtr k in _fgExpired) _fgRecent.Remove(k);

            // v2.9.22 防抖：判定闪烁（无边框游戏/覆盖层/前台瞬切）会让 HUD 整体隐现；连续 2 拍（600ms）一致才切换
            if (fs != _fsHidden)
            {
                _fsStreak = fs == _fsLastDetect ? _fsStreak + 1 : 1;
                _fsLastDetect = fs;
                if (_fsStreak < 2) return;
            }
            else { _fsStreak = 0; _fsLastDetect = fs; }

            if (fs && !_fsHidden)
            {
                _fsHidden = true;
                _fsUsedHide = action != "tuck";
                CloseDrawersAndUnpin();
                DismissAllBubbles();
                // v2.9.33：撤掉置顶——置顶分层窗口压在游戏呈现路径上会打断独立翻转，RTX HDR/Auto HDR 随之失效
                Topmost = false;
                if (_fsUsedHide) Visibility = Visibility.Hidden;
                else SetDockState(_dock.Length > 0 ? _dock : "right", true, true);
                UpdateAnimState();
            }
            else if (!fs && _fsHidden) LeaveFullscreen();
        }

        // 退出全屏：恢复置顶与显示（用户托盘主动藏的不替他打开），补弹暂存的确认请求
        private void LeaveFullscreen()
        {
            _fsHidden = false;
            Topmost = true;
            if (_userHidden) { UpdateAnimState(); return; }
            if (_fsUsedHide) Visibility = Visibility.Visible;
            else SetDockState(_dock.Length > 0 ? _dock : "right", false, true);
            UpdateAnimState();
            FlushFsQueue();
        }

        // 窗口是否铺满 HUD 所在显示器（无边框全屏/独占全屏/全屏视频统一判定）
        private bool WindowCoversMonitor(IntPtr h, System.Drawing.Rectangle b, IntPtr myHwnd)
        {
            if (h == IntPtr.Zero || h == myHwnd || !IsWindowVisible(h)) return false;
            if ((GetWindowLongEx(h, -20) & 0x80) != 0) return false;   // WS_EX_TOOLWINDOW（覆盖层/悬浮工具）
            int cloak = 0;
            if (DwmGetWindowAttribute(h, 14, out cloak, 4) == 0 && cloak != 0) return false;   // DWMWA_CLOAKED：挂起的 UWP/别的虚拟桌面的窗口
            StringBuilder cls = new StringBuilder(32);
            GetClassName(h, cls, 32);
            string c = cls.ToString();
            // 桌面/任务栏：点一下壁纸 Progman 就成前台且铺满屏幕，不是全屏应用（v2.9.34 的 10 秒规则下会让 HUD 凭空消失 10 秒）
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd" || c == "Shell_SecondaryTrayWnd") return false;
            RECT r;
            if (!GetWindowRect(h, out r)) return false;
            // 严格铺满判定（8px 容差）：最大化窗口盖住工作区但任务栏那条不盖，不算全屏
            return r.Left <= b.Left + 8 && r.Top <= b.Top + 8 && r.Right >= b.Right - 8 && r.Bottom >= b.Bottom - 8;
        }

        private void RestoreFromFullscreen()
        {
            if (_fsHidden) LeaveFullscreen();
        }

        private void TogglePin(string sec)
        {
            // 独立固定：不影响另一个抽屉
            if (sec == "ds") _pinDs = !_pinDs; else _pinZc = !_pinZc;
            bool nowPinned = sec == "ds" ? _pinDs : _pinZc;
            if (nowPinned)
            {
                CancelPanelHide();
                _hoverDrawer = null;
                if (_hoverOpened == sec) _hoverOpened = null;   // 转为固定常开
            }
            AnimateDrawer(sec, nowPinned);
        }

        private void AnimateDrawer(string sec, bool open)
        {
            Grid g = sec == "ds" ? _dsDrawer : _zcDrawer;
            StackPanel content = sec == "ds" ? _dsDrawerContent : _zcDrawerContent;
            TranslateTransform slide = sec == "ds" ? _dsSlide : _zcSlide;
            double target = sec == "ds" ? DsDrawerH : ZcDrawerH;
            bool wasOpen = sec == "ds" ? _openDs : _openZc;
            // 已处于目标状态（悬停已展开、单击转固定）：只更新状态，不重放入场动画，避免画面抽动
            if (open && wasOpen) { if (sec == "ds") _openDs = true; else _openZc = true; }
            else
            {
            Duration dur = new Duration(TimeSpan.FromMilliseconds(180));
            CubicEase ease = new CubicEase(); ease.EasingMode = EasingMode.EaseOut;
            if (_orient == "h")
            {
                // v2.9.15 横向：抽屉作为右侧面板向右弹出——动画抽屉格宽（高度动画清掉）
                DoubleAnimation adw = new DoubleAnimation(open ? (sec == "ds" ? DsDrawerW : ZcDrawerW) : 0, dur);
                adw.EasingFunction = ease;
                g.BeginAnimation(FrameworkElement.HeightProperty, null);
                g.Height = double.NaN;
                g.BeginAnimation(FrameworkElement.WidthProperty, adw);
            }
            else
            {
            // 从当前值出发（DoubleAnimation 只给 To），中断时无跳变
            DoubleAnimation ah = new DoubleAnimation(open ? target : 0, dur);
            ah.EasingFunction = ease;
            g.BeginAnimation(FrameworkElement.HeightProperty, ah);
            g.BeginAnimation(FrameworkElement.WidthProperty, null);
            g.Width = double.NaN;
            }
            DoubleAnimation ao = new DoubleAnimation(open ? 1 : 0, new Duration(TimeSpan.FromMilliseconds(open ? 200 : 110)));
            content.BeginAnimation(UIElement.OpacityProperty, ao);
            if (open)
            {
                slide.BeginAnimation(TranslateTransform.YProperty, null);
                slide.Y = -10;
                DoubleAnimation asl = new DoubleAnimation(-10, 0, dur);
                asl.EasingFunction = ease;
                slide.BeginAnimation(TranslateTransform.YProperty, asl);
            }
            }
            if (sec == "ds") _openDs = open; else _openZc = open;
            if (!open && _hoverOpened == sec) _hoverOpened = null;

            Duration wdur = new Duration(TimeSpan.FromMilliseconds(180));
            CubicEase wease = new CubicEase(); wease.EasingMode = EasingMode.EaseOut;
            if (_orient == "h")
            {
                // 横向：窗口宽跟随右伸，高恒定
                double newW = ClosedWidthNow() + (_openDs ? DsDrawerW : 0) + (_openZc ? ZcDrawerW : 0);
                DoubleAnimation aww = new DoubleAnimation(newW, wdur);
                aww.EasingFunction = wease;
                BeginAnimation(Window.WidthProperty, aww);
                BeginAnimation(Window.HeightProperty, null);
                Height = HBarH;
                _windowH = HBarH;
                return;
            }
            // 纵向：窗口高度跟随抽屉伸缩（两个抽屉独立求和，底部不留透明空底）
            double newH = ClosedHeightNow() + (_openDs ? DsDrawerH : 0) + (_openZc ? ZcDrawerH : 0);
            DoubleAnimation aw = new DoubleAnimation(newH, wdur);
            aw.EasingFunction = wease;
            BeginAnimation(Window.HeightProperty, aw);
            if (_dock == "bottom" && Math.Abs(newH - _windowH) > 0.5)
            {
                // 贴底时窗口高度变化底边固定：Top 反向补偿（与 UpdateHeightNow 同向）
                DoubleAnimation at = new DoubleAnimation(Top - (newH - _windowH), wdur);
                at.EasingFunction = wease;
                BeginAnimation(Window.TopProperty, at);
            }
            _windowH = newH;
        }

        private void CloseDrawersAndUnpin()
        {
            _pinDs = _pinZc = false;
            _hoverDrawer = null;
            _hoverOpened = null;
            if (_openDs) AnimateDrawer("ds", false);
            if (_openZc) AnimateDrawer("zc", false);
        }

        // 布局调试：-popup:ds|zc 启动即固定展开对应抽屉
        private static void Dbg(string msg)
        {
            if (!Ui.DebugLogEnabled) return;   // 生产路径静默，防 anim-err.log 无限增长
            try { System.IO.File.AppendAllText(Path.Combine(SettingsData.ExeDir, "anim-err.log"), msg + Environment.NewLine); } catch { }
        }

        // 回归测试：悬停展开/离开收回/切换悬停（-hovertest）
        private DispatcherTimer _hoverTestTimer;
        public void DebugHoverTest()
        {
            Dbg("hovertest begin");
            var steps = new Action[] {
                delegate { RaiseHover(_zcRow, true); Dbg("t0 enter zc"); },
                delegate { Dbg("t600 openZc=" + (_zcDrawer.ActualHeight > 0) + " zcH=" + (int)_zcDrawer.ActualHeight); RaiseHover(_zcRow, false); Dbg("t600 leave zc"); },
                delegate { Dbg("t1200 zcH=" + (int)_zcDrawer.ActualHeight + " <- 期望 0（离开已收回）"); RaiseHover(_dsRow, true); Dbg("t1200 enter ds"); },
                delegate { Dbg("t1800 dsH=" + (int)_dsDrawer.ActualHeight + " zcH=" + (int)_zcDrawer.ActualHeight); RaiseHover(_dsRow, false); },
                delegate { Dbg("t2400 dsH=" + (int)_dsDrawer.ActualHeight + " <- 期望 0"); },
            };
            _hoverTestTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            int i = 0;
            _hoverTestTimer.Tick += delegate
            {
                if (i < steps.Length) { steps[i](); i++; }
                else { _hoverTestTimer.Stop(); Dbg("hovertest end"); }
            };
            _hoverTestTimer.Start();
        }

        private void RaiseHover(Grid row, bool enter)
        {
            var args = new MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount)
            {
                RoutedEvent = enter ? Mouse.MouseEnterEvent : Mouse.MouseLeaveEvent,
                Source = row,
            };
            row.RaiseEvent(args);
        }

        // 回归测试：单击固定/收回链路（-pintest）
        public void DebugPinTest()
        {
            Dbg("pintest begin");
            var steps = new Action[] {
                delegate { OnRowDownCore("zc", false); Dbg("t0 click zc"); },
                delegate { Dbg("t400 pinZc=" + _pinZc + " zcH=" + (int)_zcDrawer.ActualHeight + " dsH=" + (int)_dsDrawer.ActualHeight); OnRowDownCore("ds", false); Dbg("t400 click ds"); },
                delegate { Dbg("t800 pinZc=" + _pinZc + " pinDs=" + _pinDs + " zcH=" + (int)_zcDrawer.ActualHeight + " dsH=" + (int)_dsDrawer.ActualHeight + " <- 期望同时固定"); },
                delegate { OnRowDownCore("zc", false); Dbg("t1200 click zc again"); },
                delegate { Dbg("t1600 pinZc=" + _pinZc + " pinDs=" + _pinDs + " zcH=" + (int)_zcDrawer.ActualHeight + " dsH=" + (int)_dsDrawer.ActualHeight + " <- 期望 zc 收回 ds 常开"); },
            };
            _pinTestTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            int i = 0;
            _pinTestTimer.Tick += delegate
            {
                if (i < steps.Length) { steps[i](); i++; }
                else { _pinTestTimer.Stop(); Dbg("pintest end"); }
            };
            _pinTestTimer.Start();   // 必须持有引用：局部 DispatcherTimer 会被 GC 回收导致不再触发
        }

        private DispatcherTimer _pinTestTimer;



        // 调试：程序化触发 MouseEnter（复现 HoverDrawer→AnimateDrawer 路径）
        public void DebugHover(string section)
        {
            Dispatcher.CurrentDispatcher.BeginInvoke((Action)delegate
            {
                Grid row = section == "ds" ? _dsRow : _zcRow;
                try
                {
                    Dbg("DebugHover raise " + section);
                    row.RaiseEvent(new MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount)
                    {
                        RoutedEvent = Mouse.MouseEnterEvent
                    });
                    Dbg("DebugHover raised ok");
                }
                catch (Exception ex) { Dbg("hover ERR " + ex); }
            }, DispatcherPriority.ApplicationIdle);
        }

        // 布局调试：-popup:ds|zc 启动即固定展开对应抽屉
        public void DebugPopup(string section)
        {
            Dispatcher.CurrentDispatcher.BeginInvoke((Action)delegate
            {
                if (section == "ds") _pinDs = true; else _pinZc = true;
                AnimateDrawer(section, true);
            }, DispatcherPriority.ApplicationIdle);
        }

        private StackPanel RingMini(Ui.RingParts p, string caption)
        {
            StackPanel cell = new StackPanel { Width = 38 };
            p.Ring.HorizontalAlignment = HorizontalAlignment.Center;
            cell.Children.Add(p.Ring);
            TextBlock cap = new TextBlock
            {
                Text = caption,
                FontSize = 9.5,
                Foreground = Ui.Brush(0x99, 0xFF, 0xFF, 0xFF),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0),
                IsHitTestVisible = false,
            };
            _ringCaptions.Add(cap);
            cell.Children.Add(cap);
            return cell;
        }

        private Ellipse StatusDot(double size)
        {
            Ellipse e = new Ellipse
            {
                Width = size, Height = size,
                Fill = Ui.Brush(0xFF, 0x99, 0x99, 0x99),
                Stroke = Ui.Brush(0xCC, 0x20, 0x20, 0x20),
                StrokeThickness = 2,
                IsHitTestVisible = true,   // 让 Tooltip 可用
            };
            return e;
        }

        // ---------- 调试：合成数据轮播 ----------
        // 步骤0: 全绿；步骤1: 5时黄/本周绿/紧张；步骤2: 5时红/本周黄/痴呆，余额负数
        private void ApplyMock()
        {
            double[] five = { 0.80, 0.35, 0.10 };
            double[] week = { 0.60, 0.90, 0.45 };
            string[] bal = { "128.40", "12.00", "-3.50" };
            int m = _mockMood;
            ZcInfo zc = new ZcInfo();
            zc.Ok = true; zc.Level = "mock";
            zc.Five = MockLimit(five[m], 2000, DateTime.Now.AddHours(2));
            zc.Week = MockLimit(week[m], 10000, DateTime.Now.AddDays(3));
            DsInfo ds = new DsInfo();
            ds.Ok = true; ds.Currency = "CNY"; ds.Balance = bal[m]; ds.Granted = "10.00";
            _ds = ds; _zc = zc;
            ApplyData();
        }

        private LimitInfo MockLimit(double frac, double total, DateTime reset)
        {
            LimitInfo li = new LimitInfo();
            li.RemainFrac = frac;
            li.Total = total;
            li.Used = Math.Round(total * (1 - frac));
            li.ResetAt = reset;
            return li;
        }

        // ---------- HDR 双击确认（防误触） ----------
        // 单击只「武装」：按钮变琥珀色显示「确认？」，3 秒内再点才真正切换；超时自动还原。
        // 误触代价从「显示器切一次模式（黑屏几秒）」降为「按钮闪一下琥珀色」。
        private void OnHdrDown()
        {
            StopPosAnim();
            _downAt = DateTime.Now;
            double preX = Left, preY = Top;
            try { DragMove(); } catch { }
            double moved = Math.Abs(Left - preX) + Math.Abs(Top - preY);
            if (moved < 4 && (DateTime.Now - _downAt).TotalMilliseconds < 1500)
            {
                if (_tucked) { SetDockState(_dock, false, true); return; }   // 半隐藏首击只唤醒
                if (!_hdrArmed) ArmHdr();
                else { DisarmHdr(); ToggleHdrCore(); }
            }
            else UpdateDock(true);
        }

        private void ArmHdr()
        {
            _hdrArmed = true;
            AnimateHdrVisual(Ui.Col(0xB0, 0x8A, 0x50, 0x00), Ui.Col(0xFF, 0xD2, 0x4A), 0.65);
            _label.Text = "确认?";
            _label.FontSize = 13;
            SolidColorBrush tb = new SolidColorBrush(Ui.Col(0xFF, 0xFF, 0xFF));
            tb.Freeze();
            _label.Foreground = tb;
            _armTimer.Stop();
            _armTimer.Start();
        }

        private void DisarmHdr()
        {
            if (!_hdrArmed) return;
            _hdrArmed = false;
            _armTimer.Stop();
            UpdateVisual(true);
        }

        private void ToggleHdrCore()
        {
            int s = HdrCtl.ToggleHdr();   // 返回切换后的实测状态
            if (s == 1 || s == 2) ApplyHdrState(s);
            // 等 Windows 完成模式切换后再核一次（原 Thread.Sleep(800) 把 UI 线程连 GIF 一起定格 0.8 秒）
            if (_hdrRecheck != null) _hdrRecheck.Stop();
            DispatcherTimer t = _hdrRecheck ?? (_hdrRecheck = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) });
            t.Tick -= OnHdrRecheck; t.Tick += OnHdrRecheck;
            t.Start();
        }

        private DispatcherTimer _hdrRecheck;
        private void OnHdrRecheck(object sender, EventArgs e) { _hdrRecheck.Stop(); UpdateVisual(true); }

        private void AnimateScale(double to)
        {
            Duration dur = new Duration(TimeSpan.FromMilliseconds(150));
            CubicEase ease = new CubicEase(); ease.EasingMode = EasingMode.EaseOut;
            DoubleAnimation a = new DoubleAnimation(to, dur);
            a.EasingFunction = ease;
            _hdrScale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            _hdrScale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }

        // ---------- 数据刷新（后台线程 → UI 线程回填） ----------
        private void RefreshData()
        {
            _lastFetch = DateTime.Now;
            int seq = ++_fetchSeq;
            Dictionary<string, string> cfg = _cfg;
            ThreadPool.QueueUserWorkItem(delegate
            {
                DsInfo ds = DataFeed.FetchDeepSeek(cfg["deepseek_base"], cfg["deepseek_key"]);
                ZcInfo zc = DataFeed.FetchZcode(cfg);
                Dispatcher.BeginInvoke((Action)delegate
                {
                    if (seq != _fetchSeq) return;   // 乱序回填防护：旧结果不覆盖新结果
                    // v2.9.20：失败保留上一次的好数据（额度数字短暂过期远好过闪「?」）；从未成功过才走错误态「–」
                    if (ds.Ok) _ds = ds;
                    if (zc.Ok) _zc = zc;
                    ApplyData();
                });
            });
        }

        private void FillRing(Ui.RingParts p, LimitInfo li, double low, double mid)
        {
            if (li.RemainFrac < 0) { Ui.SetRing(p, -1, Colors.Black); return; }
            int mood = DataFeed.MoodFromRemain(li.RemainFrac, low, mid);
            Color c = mood == 0 ? Ui.Col(0x7C, 0xFC, 0x9E) : (mood == 1 ? Ui.Col(0xFF, 0xD2, 0x4A) : Ui.Col(0xFF, 0x6B, 0x6B));
            Ui.SetRing(p, li.RemainFrac, c);
        }

        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr hProc, IntPtr min, IntPtr max);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLongEx(IntPtr hWnd, int nIndex);
        // v2.9.35：原 DwmGetCloakedAttr 根本不是 dwmapi 的导出（每拍抛 EntryPointNotFound 被吞），挂起窗口过滤从未生效
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);
        [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, uint flags);

        private struct RECT { public int Left, Top, Right, Bottom; }
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, GW_HWNDPREV = 3;
        public bool MockCycle;          // 调试：合成数据轮播三种状态，不联网
        private int _mockMood = -1;
        private DispatcherTimer _mockTimer;

        private Color MoodColor(double frac, double low, double mid)
        {
            if (frac < 0) return Ui.Col(0xFF, 0x99, 0x99, 0x99);
            int mood = DataFeed.MoodFromRemain(frac, low, mid);
            if (mood == 0) return Ui.Col(0x7C, 0xFC, 0x9E);
            if (mood == 1) return Ui.Col(0xFF, 0xD2, 0x4A);
            return Ui.Col(0xFF, 0x6B, 0x6B);
        }

        private void SetDot(Ellipse dot, Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            dot.Fill = b;
        }

        private void ApplyData()
        {
            double low = SettingsData.Num(_cfg, "warn_low", 20) / 100.0;
            double mid = SettingsData.Num(_cfg, "warn_mid", 50) / 100.0;

            // 抽屉内容（收起时也照常填充，展开即见最新值）
            if (_ds != null && _ds.Ok) _dsBalanceText.Text = DataFeed.CurrencySymbol(_ds.Currency) + " " + _ds.Balance;
            else _dsBalanceText.Text = "--";
            if (_zc != null && _zc.Ok)
            {
                FillRing(_zcFiveRing, _zc.Five, low, mid);
                FillRing(_zcWeekRing, _zc.Week, low, mid);
            }
            else
            {
                Ui.SetRing(_zcFiveRing, -1, Colors.Black);
                Ui.SetRing(_zcWeekRing, -1, Colors.Black);
            }

            // 动画表切换（DS：余额映射心情；异常时定格不播）
            if (_ds != null && _ds.Ok)
            {
                double bal; bool num = double.TryParse(_ds.Balance, System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out bal);
                double dsWarn = SettingsData.Num(_cfg, "ds_warn", 20);
                double dsDaze = SettingsData.Num(_cfg, "ds_daze", 1);
                int mood = !num ? 0 : (bal <= dsDaze ? 2 : (bal < dsWarn ? 1 : 0));
                _dfPlayer.SetSheet(mood == 0 ? "normal" : (mood == 1 ? "worry" : "daze"));
                _dfFrozen = false;
            }
            else _dfFrozen = true;
            if (_zc != null && _zc.Ok)
            {
                // 表情驱动源：five=5小时为主 / week=周为主 / worst=取更差（设置页可选）
                double driver;
                switch (_cfg["zc_mood_source"])
                {
                    case "week": driver = _zc.Week.RemainFrac < 0 ? 1 : _zc.Week.RemainFrac; break;
                    case "worst": driver = Math.Min(_zc.Five.RemainFrac < 0 ? 1 : _zc.Five.RemainFrac, _zc.Week.RemainFrac < 0 ? 1 : _zc.Week.RemainFrac); break;
                    default: driver = _zc.Five.RemainFrac < 0 ? 1 : _zc.Five.RemainFrac; break;
                }
                double worst = driver;
                int cand = DataFeed.MoodFromRemain(worst, low, mid);
                int m = _lastZcMood;
                if (cand != m)
                {
                    bool allow = true;
                    if (m == 1 && cand == 0) allow = worst > mid + 0.05;   // 退档要高出 5 个点才回去
                    if (m == 0 && cand == 1) allow = worst <= mid;
                    if (m == 2 && cand == 1) allow = worst > low + 0.05;
                    if (m == 1 && cand == 2) allow = worst <= low;
                    if (allow) m = cand;
                }
                _lastZcMood = m;
                _zcPlayer.SetSheet(m == 0 ? "normal" : (m == 1 ? "worry" : "daze"));
                _zcFrozen = false;
            }
            else _zcFrozen = true;

            // 角标状态点：DS 单点；ZC 双点（5时/本周各自独立分档）
            if (_ds != null && _ds.Ok) SetDot(_dsDot, Ui.Col(0x7C, 0xFC, 0x9E));
            else if (_ds != null && _ds.Error != null && _ds.Error.Contains("未配置")) SetDot(_dsDot, Ui.Col(0x88, 0x99, 0x99, 0x99));
            else SetDot(_dsDot, Ui.Col(0xFF, 0x6B, 0x6B));
            if (_zc != null && _zc.Ok)
            {
                SetDot(_zcFiveDot, MoodColor(_zc.Five.RemainFrac, low, mid));
                SetDot(_zcWeekDot, MoodColor(_zc.Week.RemainFrac, low, mid));
            }
            else
            {
                SetDot(_zcFiveDot, Ui.Col(0xFF, 0x6B, 0x6B));
                SetDot(_zcWeekDot, Ui.Col(0xFF, 0x6B, 0x6B));
            }
        }

        private void UpdateVisual(bool force)
        {
            int s = HdrCtl.GetHdrState();
            if (!force && s == _lastState) return;
            ApplyHdrState(s);
        }

        private void ApplyHdrState(int s)
        {
            _lastState = s;
            if (_hdrArmed) return;   // 确认态视觉优先，不被状态轮询覆盖
            Color fill, glow, txt; double glowO;
            if (s == 2) { fill = Ui.Col(0x1F, 0x9D, 0x5C); glow = Ui.Col(0x2F, 0xD5, 0x75); glowO = 0.55; txt = Ui.Col(0xFF, 0xFF, 0xFF); }
            else if (s == 1) { fill = Ui.Col(0x35, 0x35, 0x35); glow = Ui.Col(0x00, 0x00, 0x00); glowO = 0.25; txt = Ui.Col(0xCC, 0xCC, 0xCC); }
            else { fill = Ui.Col(0x8A, 0x64, 0x00); glow = Ui.Col(0xFF, 0xD2, 0x4A); glowO = 0.5; txt = Ui.Col(0xFF, 0xFF, 0xD2, 0x4A); }
            AnimateHdrVisual(fill, glow, glowO);
            _label.Text = "HDR";
            _label.FontSize = 14;
            SolidColorBrush tb = new SolidColorBrush(txt);
            tb.Freeze();
            _label.Foreground = tb;
        }

        private void AnimateHdrVisual(Color fill, Color glow, double glowOpacity)
        {
            Duration dur = new Duration(TimeSpan.FromMilliseconds(260));
            CubicEase ease = new CubicEase(); ease.EasingMode = EasingMode.EaseOut;
            ColorAnimation ca = new ColorAnimation(fill, dur);
            ca.EasingFunction = ease;
            ColorAnimation ga = new ColorAnimation(glow, dur);
            ga.EasingFunction = ease;
            DoubleAnimation go = new DoubleAnimation(0, dur);   // 纯透明材质上光晕即白圈，全部去掉
            _hdrFill.BeginAnimation(SolidColorBrush.ColorProperty, ca);
            _hdrGlow.BeginAnimation(DropShadowEffect.ColorProperty, ga);
            _hdrGlow.BeginAnimation(DropShadowEffect.OpacityProperty, go);
        }

        private Border Sep()
        {
            return new Border
            {
                Height = 1,
                Margin = new Thickness(10, 3, 10, 3),
                Background = _sepBrush ?? Ui.Brush(0x26, 0xFF, 0xFF, 0xFF),
                IsHitTestVisible = false,
            };
        }

        // ---------- 边缘吸附 + 半隐藏 ----------
        // 释放 Left/Top 上的 HoldEnd 动画并把当前值固化为基础值，避免回跳/与 DragMove 打架
        private void StopPosAnim()
        {
            DependencyProperty lp = Window.LeftProperty;
            DependencyProperty tp = Window.TopProperty;
            double x = Left, y = Top;
            BeginAnimation(lp, null);
            BeginAnimation(tp, null);
            Left = x; Top = y;
        }

        private void MoveWidgetTo(double x, double y, bool animate)
        {
            if (!animate) { Left = x; Top = y; return; }
            Duration dur = new Duration(TimeSpan.FromMilliseconds(180));
            CubicEase ease = new CubicEase();
            ease.EasingMode = EasingMode.EaseOut;
            DoubleAnimation ax = new DoubleAnimation(Left, x, dur);
            DoubleAnimation ay = new DoubleAnimation(Top, y, dur);
            ax.EasingFunction = ease; ay.EasingFunction = ease;
            BeginAnimation(Window.LeftProperty, ax);
            BeginAnimation(Window.TopProperty, ay);
        }

        // dock 边上的目标坐标：hidden=只露 sliver；revealed=完全贴边可见；另一轴夹在工作区内
        private Point GetDockPos(string edge, bool hidden)
        {
            var m = MonitorWorkingArea();
            Rect wa = new Rect(m.X, m.Y, m.Width, m.Height);
            double w = Width, h = Height;
            double cx = Math.Max(wa.Left, Math.Min(Left, wa.Right - w));
            double cy = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - h));
            // 竖版侧栏 w≠h：左右边弹出按 w，上下边弹出按 h（旧版 64×64 正方时两者等价）
            double s;
            if (hidden) s = Sliver;
            else s = (edge == "left" || edge == "right") ? w : h;
            switch (edge)
            {
                case "left": return new Point(wa.Left + s - w, cy);
                case "right": return new Point(wa.Right - s, cy);
                case "top": return new Point(cx, wa.Top + s - h);
                default: return new Point(cx, wa.Bottom - s);
            }
        }

        private void SetDockState(string edge, bool hidden, bool animate)
        {
            _dock = edge; _tucked = hidden;
            EnsureLayout();   // v2.9.13：auto 朝向/横向抽屉侧随贴边变化，先重建再定位（GetDockPos 读新宽高）
            if (hidden) CloseDrawersAndUnpin();   // 缩回时收起抽屉
            Point p = GetDockPos(edge, hidden);
            MoveWidgetTo(p.X, p.Y, animate);
            UpdateAnimState();   // 半隐藏态角色像素不可见 → 停渲染
        }

        // 按当前窗口位置评估吸附：与某边缘的有符号距离 < SnapPx（负值=已越出边缘）即吸附并半隐藏
        // HUD 所在显示器的工作区（物理像素 → DIP）；多显示器下吸附判定必须用它
        private System.Drawing.Rectangle MonitorWorkingArea()
        {
            try
            {
                var wa = WF.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
                double dpix = 1.0;
                try { dpix = System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }
                return new System.Drawing.Rectangle(
                    (int)Math.Round(wa.X / dpix), (int)Math.Round(wa.Y / dpix),
                    (int)Math.Round(wa.Width / dpix), (int)Math.Round(wa.Height / dpix));
            }
            catch { var wa = SystemParameters.WorkArea; return new System.Drawing.Rectangle((int)wa.Left, (int)wa.Top, (int)wa.Width, (int)wa.Height); }
        }

        // WM_DPICHANGED(0x02E0) → 重新贴边定位（PMv2 下 WPF 原生清晰重绘，位置自行校正）
        // WM_DISPLAYCHANGE(0x007E) → HDR/分辨率切换时立即重读状态，不等 3 秒轮询
        // WM_POWERBROADCAST(0x0218) / WM_WTSSESSION_CHANGE(0x02B1) → 熄屏、锁屏状态
        private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case 0x02E0:
                    Dispatcher.BeginInvoke((Action)delegate
                    {
                        try
                        {
                            UpdateHeightNow();
                            if (_dock.Length > 0 && !_fsHidden) SetDockState(_dock, _tucked, false);
                        }
                        catch { }
                    }, DispatcherPriority.Background);
                    break;
                case 0x007E:
                    Dispatcher.BeginInvoke((Action)delegate { try { UpdateVisual(false); } catch { } }, DispatcherPriority.Background);
                    break;
                case 0x0218:
                    // PBT_POWERSETTINGCHANGE(0x8013)：POWERBROADCAST_SETTING { Guid(16) ; DataLength(4) ; Data(1)@20 }，0=灭 1=亮 2=变暗
                    if (wParam.ToInt32() == 0x8013) SetDisplayOff(Marshal.ReadByte(lParam, 20) == 0);
                    else if (wParam.ToInt32() == 0x12) SetDisplayOff(false);   // PBT_APMRESUMEAUTOMATIC：唤醒必定回亮
                    break;
                case 0x02B1:
                    int r = wParam.ToInt32();
                    if (r == 0x7) _sessionLocked = true;      // WTS_SESSION_LOCK
                    else if (r == 0x8) _sessionLocked = false; // WTS_SESSION_UNLOCK
                    else break;
                    UpdateAnimState();
                    break;
            }
            return IntPtr.Zero;
        }

        private bool _displayOff, _sessionLocked, _restarting, _cloaked;
        private void SetDisplayOff(bool off)
        {
            if (off == _displayOff) return;
            _displayOff = off;
            UpdateAnimState();
        }

        private void UpdateDock(bool animate)
        {
            var m = MonitorWorkingArea();
            Rect wa = new Rect(m.X, m.Y, m.Width, m.Height);
            double L = Left, T = Top, w = Width, h = Height;
            string best = ""; double bestV = double.MaxValue;
            if (L - wa.Left < SnapPx && L - wa.Left < bestV) { best = "left"; bestV = L - wa.Left; }
            if (wa.Right - (L + w) < SnapPx && wa.Right - (L + w) < bestV) { best = "right"; bestV = wa.Right - (L + w); }
            if (T - wa.Top < SnapPx && T - wa.Top < bestV) { best = "top"; bestV = T - wa.Top; }
            if (wa.Bottom - (T + h) < SnapPx && wa.Bottom - (T + h) < bestV) { best = "bottom"; bestV = wa.Bottom - (T + h); }
            if (best.Length == 0) { _dock = ""; _tucked = false; }
            else SetDockState(best, DockAutoHide(), animate);   // v2.9.13：仅吸附模式贴边不半隐藏
        }
    }
}

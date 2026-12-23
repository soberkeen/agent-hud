# 端到端验证：无边框窗体铺满主显示器 -> HUD 应隐藏；关闭 -> HUD 应回来
Add-Type -AssemblyName System.Windows.Forms
Add-Type -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out R r);
public struct R { public int L, T, Rt, B; }
'@ -Name FS -Namespace E2E

$hud = (Get-Process agent-hud).MainWindowHandle
$visible = [E2E.FS]::IsWindowVisible($hud)
Write-Output ("start HUD visible=" + $visible)

# 1) 无边框窗体铺满主显示器（Bounds 直接钉到屏幕矩形，无标题栏）
$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = "None"
$form.StartPosition = "Manual"
$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$form.Bounds = $screen
$form.TopMost = $true
$form.Show()
$form.Focus()
Write-Output ("borderless form bounds=" + $screen.Width + "x" + $screen.Height)
Start-Sleep -Milliseconds 1200
$vis1 = [E2E.FS]::IsWindowVisible($hud)
Write-Output ("form期间 HUD visible=" + $vis1 + " (期望 False=已让位)")

# 2) 关掉窗体
$form.Close()
$form.Dispose()
Start-Sleep -Milliseconds 1500
$vis2 = [E2E.FS]::IsWindowVisible($hud)
Write-Output ("关闭后 HUD visible=" + $vis2 + " (期望 True=恢复)")
if (-not $vis1 -and $vis2) { Write-Output "RESULT_PASS" } else { Write-Output "RESULT_FAIL" }

# FramePlayer 回归测试：把 tools\frameplayer-test.cs 与 agent-hud.cs 一起编译（-main:TestMain）到 .zcode\tmp\fp-test\，
# 复制 assets 后运行；退出码 = 测试失败项数（0=全过）。无 GUI、不碰单实例互斥锁、不联网。
$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$gac = 'C:\Windows\Microsoft.NET\assembly\GAC_MSIL'
$out = Join-Path $root '.zcode\tmp\fp-test'
New-Item -ItemType Directory -Force -Path "$out\assets" | Out-Null
Copy-Item (Join-Path $root 'assets\*.gif') "$out\assets\" -Force
$ref = @(
    "-r:$fw\WPF\PresentationFramework.dll", "-r:$fw\WPF\PresentationCore.dll", "-r:$fw\WPF\WindowsBase.dll", "-r:$fw\System.Xaml.dll",
    "-r:$fw\System.Web.Extensions.dll", "-r:$fw\System.Windows.Forms.dll", "-r:$fw\System.Drawing.dll",
    "-r:$gac\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll",
    "-r:$gac\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll"
)
$res = @("-res:$(Join-Path $root 'icon-dafeiyu.png'),Icon.Dafeiyu.png", "-res:$(Join-Path $root 'icon-zcode.png'),Icon.Zcode.png")
& (Join-Path $fw 'csc.exe') -nologo -main:TestMain -out:"$out\fp-test.exe" @ref @res (Join-Path $root 'agent-hud.cs') (Join-Path $PSScriptRoot 'frameplayer-test.cs')
if ($LASTEXITCODE -ne 0) { throw "frameplayer-test 编译失败 (exit $LASTEXITCODE)" }
& "$out\fp-test.exe"
exit $LASTEXITCODE

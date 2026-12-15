param([Parameter(Mandatory)][string]$Work,[Parameter(Mandatory)][ValidateSet('same','cancel','bad-signature','bad-zip','success','rollback','broken-start')][string]$Case)
$ErrorActionPreference='Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class TestDialog {
    delegate bool EnumProc(IntPtr hwnd, IntPtr arg);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc cb,IntPtr arg);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h,StringBuilder buffer,int size);
    [DllImport("user32")] static extern IntPtr GetDlgItem(IntPtr h,int id);
    [DllImport("user32")] static extern bool PostMessage(IntPtr h,int msg,IntPtr w,IntPtr l);
    public static bool Click(int pid,int id) {
        bool found=false;
        EnumWindows((h,arg)=>{uint p;GetWindowThreadProcessId(h,out p);if(p!=pid)return true;
        var title=new StringBuilder(256);GetWindowText(h,title,256);
        if(title.ToString()!="启动器更新")return true;
        var button=GetDlgItem(h,id);if(button!=IntPtr.Zero)found=PostMessage(button,0xf5,IntPtr.Zero,IntPtr.Zero);return !found;},IntPtr.Zero);return found;
    }
}
'@
$old=Join-Path $Work 'source/bin/Release/net10.0-windows';$root=Join-Path $Work ($Case+'-'+[guid]::NewGuid().ToString('N'));Copy-Item $old $root -Recurse
$env:DSH_HOME=Join-Path $root 'test-home';$null=New-Item -ItemType Directory $env:DSH_HOME
$env:npm_config_offline='true'
$cli=Join-Path $root 'node_modules/@deepseek-ai/dsh';$null=New-Item -ItemType Directory -Force "$cli/lib";[IO.File]::WriteAllText("$cli/lib/bin.js",'// fixture');[IO.File]::WriteAllText("$root/dsh.cmd",'@exit /b 0');[IO.File]::WriteAllText("$cli/package.json",'{"version":"0.3.0-rc.2"}')
[IO.File]::WriteAllText("$Work/mode",$Case);[IO.File]::WriteAllText("$Work/requests",'');$dll=Join-Path $root 'DSH-Launcher.dll';$hash=(Get-FileHash $dll).Hash;$lock=$null
function Requests {if(Test-Path "$Work/requests"){[IO.File]::ReadAllText("$Work/requests")}}
function Wait-For($test,[int]$seconds){$clock=[Diagnostics.Stopwatch]::StartNew();do{if(& $test){return};Start-Sleep -Milliseconds 100}while($clock.Elapsed.TotalSeconds -lt $seconds);throw "Timeout: $test at $root"}
function OldLog {try{[IO.File]::ReadAllText("$root/DSH-Launcher.log")}catch{''}}
try {
 $proc=Start-Process -FilePath "$root/DSH-Launcher.exe" -WorkingDirectory $root -PassThru
 Wait-For { (Requests) -match 'latest' } 20
 if($Case -eq 'rollback'){$lock=[IO.File]::Open("$root/session-states.mjs",'Open','Read','Read')}
 if($Case -ne 'same') { $id=if($Case -eq 'cancel'){2}else{1}; Wait-For { [TestDialog]::Click($proc.Id,$id) } 12 }
 if($Case -in 'same','cancel'){Start-Sleep -Milliseconds 500;if((Requests) -match 'zip|sig|json' -or $proc.HasExited){throw 'Unexpected download or shutdown'}}
 elseif($Case -in 'bad-signature','bad-zip'){ Wait-For { (OldLog) -match '签名无效|校验失败' } 12;if($proc.HasExited -or (Get-FileHash $dll).Hash -ne $hash){throw 'Tampered update changed installation'} }
 else {
   if ($Case -eq 'broken-start') {
       $watch = [Diagnostics.Stopwatch]::StartNew()
       do {
           $candidate = Get-Process DSH-Launcher -ErrorAction SilentlyContinue | Where-Object {$_.Id -ne $proc.Id -and $_.Path -eq "$root\DSH-Launcher.exe"} | Select-Object -First 1
           if ($candidate) { $candidate.Kill(); break }
           Start-Sleep -Milliseconds 10
       } while ($watch.Elapsed.TotalSeconds -lt 20)
       if (!$candidate) { throw 'New launcher was not observed' }
   }
   Wait-For { (Get-ChildItem -LiteralPath $root -Directory -Filter '.launcher-update-*' | Where-Object {Test-Path "$($_.FullName)/result.txt"}) } 70
   $stage=(Get-ChildItem -LiteralPath $root -Directory -Filter '.launcher-update-*').FullName;$result=[IO.File]::ReadAllText("$stage/result.txt");Write-Host $result
   if($Case -eq 'success'){if($result -ne 'updated v3.0.0' -or [Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion -notlike '3.0.0*'){throw 'Bad installed version'}}
   else {if($result -notlike 'rollback:*' -or (Get-FileHash $dll).Hash -ne $hash){throw 'Rollback failed'}}
 }
 if([IO.File]::ReadAllText("$cli/package.json") -ne '{"version":"0.3.0-rc.2"}'){throw 'Runtime modified'}; Write-Host "PASS $Case"
} finally {
 if($lock){$lock.Dispose()};Get-Process DSH-Launcher -ErrorAction SilentlyContinue|Where-Object {$_.Path -and $_.Path.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)}|Stop-Process -Force
}

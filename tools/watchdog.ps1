# Kills the dotnet and node processes whose command line names a worktree (the tag) above 8 GB of private bytes; stops
# after 3 hours. Started by tools/modes.sh beside the runs it guards.
param([string]$Tag = "claude_preinit", [long]$Limit = 8GB, [string]$Log = "watchdog.log")
$end = (Get-Date).AddHours(3)
while ((Get-Date) -lt $end) {
  Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' or Name='node.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -and $_.CommandLine.Contains($Tag) } |
    ForEach-Object {
      $p = Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue
      if ($p -and $p.PrivateMemorySize64 -gt $Limit) {
        "$(Get-Date -Format o) killing $($p.Id) $($p.PrivateMemorySize64)" | Out-File -Append $Log
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
      }
    }
  Start-Sleep -Seconds 2
}

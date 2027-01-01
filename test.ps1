# 分組平行跑全部測試；用法：powershell -ExecutionPolicy Bypass -File test.ps1
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
dotnet build tests\GitDesk.Tests -v q --nologo
if ($LASTEXITCODE) { exit 1 }
# 一個程序只能有一個畫面執行緒，所以每個畫面流程各用一個程序
$groups = '!~UiTests', '~Everyday_flow', '~Remote_flow', '~Less_common_actions', '~Real_dialogs', '~Layout_holds', '~Update_prompt', '~Issue_links', '~Undo_commits', '~Undo_merges', '~Filter_graph', '~Palette_search', '~Drag_branches'
$results = Join-Path ([IO.Path]::GetTempPath()) ("gitdesk-results-" + [guid]::NewGuid())
$procs = for ($i = 0; $i -lt $groups.Count; $i++) {
    Start-Process dotnet -PassThru -WindowStyle Hidden -ArgumentList 'test', 'tests\GitDesk.Tests', '--no-build', '-v', 'q',
        '--filter', "FullyQualifiedName$($groups[$i])", '--logger', "trx;LogFileName=$i.trx", '--results-directory', "`"$results`""
}
$procs | Wait-Process
$bad = 0
for ($i = 0; $i -lt $groups.Count; $i++) {
    $file = Join-Path $results "$i.trx"
    $passed = 0; $total = 0; $fails = @()
    if (Test-Path $file) {
        [xml]$x = Get-Content $file -Encoding UTF8 -Raw
        $total = [int]$x.TestRun.ResultSummary.Counters.total; $passed = [int]$x.TestRun.ResultSummary.Counters.passed
        $fails = $x.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -ne 'Passed' }
    }
    # 一項都沒跑到也算失敗，避免篩選條件寫錯卻顯示通過
    $ok = $total -gt 0 -and $passed -eq $total
    if (-not $ok) { $bad = 1 }
    "{0} {1}: {2}/{3}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $groups[$i], $passed, $total
    foreach ($f in $fails) { $f.testName; $f.Output.ErrorInfo.Message; $f.Output.ErrorInfo.StackTrace }
}
if (Test-Path $results) { Remove-Item $results -Recurse }
exit $bad

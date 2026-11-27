param(
    [string]$DeployDir = "",
    [string]$BetterGiDir = ""
)

$ErrorActionPreference = "Stop"

$solutionRoot = $PSScriptRoot
$desktopProj  = Join-Path $solutionRoot "src\Companion.Desktop\Companion.Desktop.csproj"
$publishDir   = Join-Path $solutionRoot "dist_publish"
$distDir      = Join-Path $solutionRoot "dist"
$jsSrcDir     = Join-Path $solutionRoot "src\Companion.Infrastructure\SchedulerEngine"

Write-Host "=== 1. 全量 Release 编译与自动化测试门禁 ===" -ForegroundColor Cyan
dotnet build (Join-Path $solutionRoot "BetterGiCompanion.sln") -c Release
if ($LASTEXITCODE -ne 0) { throw "Release 编译失败" }

dotnet test (Join-Path $solutionRoot "BetterGiCompanion.sln") -c Release --no-build --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "xUnit 自动化测试未通过" }

node --check (Join-Path $jsSrcDir "main.js")
if ($LASTEXITCODE -ne 0) { throw "main.js 语法校验失败" }

node (Join-Path $solutionRoot "tests\Companion.SchedulerJs.Tests\main.test.js")
if ($LASTEXITCODE -ne 0) { throw "Node.js 调度引擎单测未通过" }

Write-Host "`n=== 2. 单文件绿色发布 (win-x64, AssemblyName=BgiHudPlugin.exe) ===" -ForegroundColor Cyan
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
New-Item -ItemType Directory -Force -Path $distDir | Out-Null

dotnet publish $desktopProj `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:PublishSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败" }

$builtExe = Join-Path $publishDir "BgiHudPlugin.exe"
if (-not (Test-Path $builtExe)) { throw "未找到发布产物: $builtExe" }

$distExe = Join-Path $distDir "BgiHudPlugin.exe"
Copy-Item -Force $builtExe $distExe
Remove-Item -Recurse -Force $publishDir -ErrorAction SilentlyContinue

$hDist = (Get-FileHash $distExe -Algorithm SHA256).Hash
Write-Host "dist\BgiHudPlugin.exe    SHA256: $hDist ($((Get-Item $distExe).Length) bytes)" -ForegroundColor Green

if (-not [string]::IsNullOrWhiteSpace($DeployDir)) {
    Write-Host "`n=== 3. 部署至指定目录（仅覆盖 BgiHudPlugin.exe，绝不触碰个人 JSON） ===" -ForegroundColor Cyan
    if (-not (Test-Path $DeployDir)) {
        New-Item -ItemType Directory -Force -Path $DeployDir | Out-Null
    }
    $runningHud = Get-Process BgiHudPlugin -ErrorAction SilentlyContinue
    if ($runningHud) {
        Write-Host "检测到运行中的旧版 BgiHudPlugin 进程，先优雅关闭以释放文件锁..." -ForegroundColor Yellow
        $runningHud | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
    }
    $targetExe = Join-Path $DeployDir "BgiHudPlugin.exe"
    $oldExe    = Join-Path $DeployDir "BgiHudPlugin_old.exe"
    try {
        Copy-Item -Force $distExe $targetExe -ErrorAction Stop
    } catch {
        if (Test-Path $oldExe) { Remove-Item -Force $oldExe -ErrorAction SilentlyContinue }
        Move-Item -Path $targetExe -Destination $oldExe -Force
        Copy-Item -Force $distExe $targetExe
        Write-Host "已通过安全热替换部署新版 BgiHudPlugin.exe。" -ForegroundColor Yellow
    }
    $hTarget = (Get-FileHash $targetExe -Algorithm SHA256).Hash
    Write-Host "Target\BgiHudPlugin.exe  SHA256: $hTarget ($((Get-Item $targetExe).Length) bytes)" -ForegroundColor Green
    if ($hDist -ne $hTarget) { throw "双端 SHA256 不一致！" }

    Write-Host "`n目标目录个人配置文件完好核验：" -ForegroundColor Green
    Get-ChildItem $DeployDir -Filter "hud_*.json" -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host ("  - {0,-28} {1,8} bytes  (LastWrite: {2})" -f $_.Name, $_.Length, $_.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"))
    }
}

if (-not [string]::IsNullOrWhiteSpace($BetterGiDir) -and (Test-Path $BetterGiDir)) {
    Write-Host "`n=== 4. 同步 V8 独立调度引擎至 BetterGI 目录 ===" -ForegroundColor Cyan
    $bgiJsDir = Join-Path $BetterGiDir "User\JsScript\HudTimeScheduler"
    New-Item -ItemType Directory -Force -Path $bgiJsDir | Out-Null
    Copy-Item -Force (Join-Path $jsSrcDir "main.js") (Join-Path $bgiJsDir "main.js")
    Copy-Item -Force (Join-Path $jsSrcDir "manifest.json") (Join-Path $bgiJsDir "manifest.json")
    node --check (Join-Path $bgiJsDir "main.js")
    if ($LASTEXITCODE -ne 0) { throw "部署到 BetterGI 的 main.js 语法校验失败" }

    $hSrcJs = (Get-FileHash (Join-Path $jsSrcDir "main.js") -Algorithm SHA256).Hash
    $hBgiJs = (Get-FileHash (Join-Path $bgiJsDir "main.js") -Algorithm SHA256).Hash
    Write-Host "Src main.js SHA256: $hSrcJs" -ForegroundColor Green
    Write-Host "BGI main.js SHA256: $hBgiJs" -ForegroundColor Green
    if ($hSrcJs -ne $hBgiJs) { throw "双端 main.js SHA256 不一致！" }
}

Write-Host "`n🎉 BetterGI Companion Studio 发布与校验全部完成！" -ForegroundColor Green

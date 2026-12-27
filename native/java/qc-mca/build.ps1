# 编译 qc-mca（Breeze 区块编辑器的 Java 引擎）并同步到应用资源目录
# 用法：pwsh -File native\java\qc-mca\build.ps1
# 要求：javac / jar（JDK 8 及以上；以 --release 8 编译，产物可在 Java 8+ 上运行）
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $here
if (Test-Path build) { Remove-Item build -Recurse -Force }
if (Test-Path dist) { Remove-Item dist -Recurse -Force }
New-Item -ItemType Directory -Force build, dist | Out-Null
$files = @(Get-ChildItem src\*.java | ForEach-Object { $_.FullName })
& javac --release 8 -encoding UTF-8 -Xlint:all,-options -d build @files
if ($LASTEXITCODE -ne 0) { throw 'javac 编译失败' }
& jar cfe dist\qc-mca.jar QcMca -C build .
if ($LASTEXITCODE -ne 0) { throw 'jar 打包失败' }
$asset = Join-Path $here '..\..\..\src\Quartzcraft\Assets\java'
New-Item -ItemType Directory -Force $asset | Out-Null
Copy-Item dist\qc-mca.jar (Join-Path $asset 'qc-mca.jar') -Force
Get-Item dist\qc-mca.jar, (Join-Path $asset 'qc-mca.jar') | ForEach-Object { '{0}  {1} bytes' -f $_.FullName, $_.Length }

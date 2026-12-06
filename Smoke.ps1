param([switch]$SkipBuild)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $SkipBuild) {
    & dotnet build (Join-Path $root 'UnityGamingServicesLocalMock.csproj') --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    & dotnet build (Join-Path $root 'samples/ExampleCloudCode/ExampleCloudCode.csproj') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Example module build failed.' }
}

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
$listener.Stop()
$proxyListener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
$proxyListener.Start()
$proxyPort = ([System.Net.IPEndPoint]$proxyListener.LocalEndpoint).Port
$proxyListener.Stop()
$base = "http://127.0.0.1:$port"
$sandbox = Join-Path $env:TEMP ('ugs-mock-smoke-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $sandbox | Out-Null
$file = Join-Path $sandbox 'store.json'
$moduleFile = Join-Path $sandbox 'modules.json'
$assembly = Join-Path $root 'bin/Debug/net8.0/UnityGamingServicesLocalMock.dll'
$sampleAssembly = Join-Path $root 'samples/ExampleCloudCode/bin/Debug/net8.0/ExampleCloudCode.dll'
if (-not (Test-Path -LiteralPath $sampleAssembly)) {
    & dotnet build (Join-Path $root 'samples/ExampleCloudCode/ExampleCloudCode.csproj') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Example module build failed.' }
}
$previousPort = $env:UGS_MOCK_PORT
$previousData = $env:UGS_MOCK_DATA_PATH
$previousModules = $env:UGS_MOCK_MODULES_PATH
$previousToken = $env:UGS_MOCK_SERVICE_TOKEN
$previousExamplePort = $env:EXAMPLE_CLOUD_CODE_PORT
$env:UGS_MOCK_PORT = "$port"
$env:UGS_MOCK_DATA_PATH = $file
$env:UGS_MOCK_MODULES_PATH = $moduleFile
$env:UGS_MOCK_SERVICE_TOKEN = 'local-service'
$env:EXAMPLE_CLOUD_CODE_PORT = "$proxyPort"
$process = $null
$sampleProcess = $null

function Start-Mock {
    $script:process = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$assembly`"") `
        -WorkingDirectory $root -WindowStyle Hidden -PassThru
    $ready = $false
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 150
        if ($script:process.HasExited) { throw 'Mock server exited before readiness.' }
        try {
            $response = Invoke-WebRequest -Uri "$base/health" -UseBasicParsing -TimeoutSec 2
            if ($response.StatusCode -eq 200) { $ready = $true; break }
        } catch { }
    }
    if (-not $ready) { throw 'Mock server did not become ready.' }
}

function Stop-Mock {
    if ($null -ne $script:process -and -not $script:process.HasExited) {
        Stop-Process -Id $script:process.Id -Force
        $script:process.WaitForExit(5000) | Out-Null
    }
    $script:process = $null
}

function Start-ExampleModule {
    $script:sampleProcess = Start-Process -FilePath 'dotnet' -ArgumentList @("`"$sampleAssembly`"") `
        -WorkingDirectory (Join-Path $root 'samples/ExampleCloudCode') -WindowStyle Hidden -PassThru
    $ready = $false
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 150
        if ($script:sampleProcess.HasExited) { throw 'Example module exited before readiness.' }
        try {
            $response = Invoke-WebRequest -Uri "http://127.0.0.1:$proxyPort/health" -UseBasicParsing -TimeoutSec 2
            if ($response.StatusCode -eq 200) { $ready = $true; break }
        } catch { }
    }
    if (-not $ready) { throw 'Example module did not become ready.' }
}

function Stop-ExampleModule {
    if ($null -ne $script:sampleProcess -and -not $script:sampleProcess.HasExited) {
        Stop-Process -Id $script:sampleProcess.Id -Force
        $script:sampleProcess.WaitForExit(5000) | Out-Null
    }
    $script:sampleProcess = $null
}

function Request($method, $path, $token, $payload) {
    $headers = @{ Authorization = "Bearer $token" }
    $args = @{ Uri = "$base$path"; Method = $method; Headers = $headers;
        UseBasicParsing = $true; TimeoutSec = 4 }
    if ($null -ne $payload) {
        $args.ContentType = 'application/json'
        $args.Body = $payload | ConvertTo-Json -Depth 30 -Compress
    }
    try {
        $response = Invoke-WebRequest @args
        return @{ Status = [int]$response.StatusCode; Data = ($response.Content | ConvertFrom-Json) }
    } catch [System.Net.WebException] {
        $response = $_.Exception.Response
        if ($null -eq $response) { throw }
        return @{ Status = [int]$response.StatusCode; Data = $null }
    }
}

function Equal($actual, $expected, $message) {
    if ($actual -ne $expected) { throw "$message : expected $expected, got $actual" }
}

try {
    Start-Mock
    Start-ExampleModule
    $protected = '/v1/data/projects/project-test/players/player-A/protected/items'
    $custom = '/v1/data/projects/project-test/custom/world-boss/private/items'
    Equal (Request 'GET' $protected 'bad-token' $null).Status 401 'Authentication required'
    Equal (Request 'GET' $protected 'local-player:player-B' $null).Status 403 'Player isolation'
    Equal (Request 'POST' $protected 'local-player:player-A' @{ key='state';value=@{rank=1} }).Status 403 'Protected write server only'
    $first = Request 'POST' $protected 'local-service' @{ key='state';value=@{rank=1} }
    Equal $first.Status 200 'Initial protected write'
    if ([string]::IsNullOrWhiteSpace($first.Data.writeLock)) { throw 'Missing writeLock' }
    $read = Request 'GET' ($protected + '?keys=state') 'local-player:player-A' $null
    Equal $read.Status 200 'Owner read'
    Equal $read.Data.results[0].value.rank 1 'Stored rank'
    Equal $read.Data.results[0].writeLock $first.Data.writeLock 'Read lock parity'
    $second = Request 'POST' $protected 'local-service' @{ key='state';value=@{rank=2};writeLock=$first.Data.writeLock }
    Equal $second.Status 200 'CAS write'
    Equal (Request 'POST' $protected 'local-service' @{ key='state';value=@{rank=999};writeLock=$first.Data.writeLock }).Status 409 'Stale writeLock rejected'
    Equal (Request 'GET' ($protected + '?keys=state') 'local-service' $null).Data.results[0].value.rank 2 'Conflict leaves data unchanged'
    Equal (Request 'GET' ($protected + '?keys=state') 'local-player:player-B' $null).Status 403 'Cross player protected read'
    Equal (Request 'POST' $custom 'local-service' @{ key='world';value=@{phase=3} }).Status 200 'Custom private write'
    Equal (Request 'GET' ($custom + '?keys=world') 'local-service' $null).Data.results[0].value.phase 3 'Custom private read'
    Equal (Request 'GET' $custom 'local-player:player-A' $null).Status 403 'Custom private server only'
    $otherProject = '/v1/data/projects/other-project/players/player-A/protected/items'
    Equal (Request 'GET' ($otherProject + '?keys=state') 'local-player:player-A' $null).Data.results.Count 0 'Project data isolation'
    # Two concurrent writes with the same lock: exactly one may commit.
    $concurrent = Request 'POST' $protected 'local-service' @{ key='concurrent';value=@{rank=0} }
    Equal $concurrent.Status 200 'Concurrent fixture creation'
    Add-Type -AssemblyName System.Net.Http
    $http = [System.Net.Http.HttpClient]::new()
    try {
        $http.DefaultRequestHeaders.Authorization =
            [System.Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', 'local-service')
        $payloadA = @{key='concurrent';value=@{rank=1};writeLock=$concurrent.Data.writeLock} | ConvertTo-Json -Depth 10 -Compress
        $payloadB = @{key='concurrent';value=@{rank=2};writeLock=$concurrent.Data.writeLock} | ConvertTo-Json -Depth 10 -Compress
        $bodyA = [System.Net.Http.StringContent]::new($payloadA, [System.Text.Encoding]::UTF8, 'application/json')
        $bodyB = [System.Net.Http.StringContent]::new($payloadB, [System.Text.Encoding]::UTF8, 'application/json')
        try {
            $taskA = $http.PostAsync("$base$protected", $bodyA)
            $taskB = $http.PostAsync("$base$protected", $bodyB)
            [System.Threading.Tasks.Task]::WaitAll(@($taskA, $taskB))
            $codes = @([int]$taskA.Result.StatusCode, [int]$taskB.Result.StatusCode) | Sort-Object
            Equal $codes[0] 200 'Concurrent CAS winner'
            Equal $codes[1] 409 'Concurrent CAS loser'
        } finally { $bodyA.Dispose(); $bodyB.Dispose() }
    } finally { $http.Dispose() }
    $committed = (Request 'GET' ($protected + '?keys=concurrent') 'local-service' $null).Data.results[0].value.rank
    if ($committed -notin @(1, 2)) { throw 'Concurrent CAS stored invalid state.' }
    $registrationPath = '/__local/modules/register'
    Equal (Request 'POST' $registrationPath 'local-player:player-A' @{projectId='project-test';moduleName='HeroBattle';functionName='HeroBattle_Start';mode='static';output=@{success=$true};expectedRevision=0}).Status 403 'Player cannot register modules'
    Equal (Request 'POST' '/v1/projects/project-test/modules/HeroBattle/NotReal' 'local-player:player-A' @{params=@{command=@{}}}).Status 404 'Unknown Cloud Code endpoint must fail closed'
    Equal (Request 'POST' '/v1/projects/project-test/modules/HeroBattle/HeroBattle_Start' 'local-player:player-A' @{params=@{command=@{}}}).Status 404 'Unregistered gameplay authority cannot fake success'
    $unbound = Request 'POST' $registrationPath 'local-service' @{projectId='project-test';moduleName='HeroBattle';functionName='HeroBattle_Start';mode='unbound';expectedRevision=0}
    Equal $unbound.Status 200 'Explicit unbound registration'
    Equal (Request 'POST' '/v1/projects/project-test/modules/HeroBattle/HeroBattle_Start' 'local-player:player-A' @{params=@{command=@{}}}).Status 501 'Unbound gameplay authority cannot fake success'

    $gameA = Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='SharedModule';functionName='Ping';mode='static';output=@{game='A';ready=$true};expectedRevision=0}
    $gameB = Request 'POST' $registrationPath 'local-service' @{projectId='project-B';moduleName='SharedModule';functionName='Ping';mode='static';output=@{game='B';ready=$true};expectedRevision=0}
    Equal $gameA.Status 200 'Project A module registration'
    Equal $gameB.Status 200 'Project B module registration'
    $invokeA = '/v1/projects/project-A/modules/SharedModule/Ping'
    $invokeB = '/v1/projects/project-B/modules/SharedModule/Ping'
    Equal (Request 'POST' $invokeA 'local-player:player-A' @{params=@{command=@{value=1}}}).Data.output.game 'A' 'Project A module response'
    Equal (Request 'POST' $invokeB 'local-player:player-A' @{params=@{command=@{value=1}}}).Data.output.game 'B' 'Project B module response'
    Equal (Request 'POST' '/v1/projects/project-C/modules/SharedModule/Ping' 'local-player:player-A' @{params=@{}}).Status 404 'Project C cannot inherit modules'
    Equal (Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='SharedModule';functionName='Ping';mode='static';output=@{game='changed'};expectedRevision=0}).Status 409 'Module revision CAS conflict'
    $updated = Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='SharedModule';functionName='Ping';mode='static';output=@{game='A2'};expectedRevision=1}
    Equal $updated.Status 200 'Module update with expected revision'
    Equal $updated.Data.revision 2 'Module revision increments'
    Equal (Request 'POST' $invokeA 'local-player:player-A' @{params=@{}}).Data.output.game 'A2' 'Updated project A module'
    Equal (Request 'POST' $invokeB 'local-player:player-A' @{params=@{}}).Data.output.game 'B' 'Project B unchanged'
    $list = Request 'GET' '/__local/modules?projectId=project-A' 'local-service' $null
    Equal $list.Status 200 'Registered modules list'
    Equal $list.Data.modules.Count 1 'Project A registry isolation'
    Equal (Request 'GET' '/__local/modules' 'local-player:player-A' $null).Status 403 'Module registry service only'

    $proxyTarget = "http://127.0.0.1:$proxyPort/invoke"
    Equal (Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='ExampleCloudCode';functionName='Run';mode='proxy';targetUrl=$proxyTarget;expectedRevision=0}).Status 200 'Local proxy module registration'
    $proxyResult = Request 'POST' '/v1/projects/project-A/modules/ExampleCloudCode/Run' 'local-player:player-A' @{params=@{command=@{level=7}}}
    Equal $proxyResult.Status 200 'Local proxy invocation'
    Equal $proxyResult.Data.output.module 'ExampleCloudCode' 'Actual independent module invoked'
    Equal $proxyResult.Data.output.received.command.level 7 'Proxy preserves module params'
    Equal (Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='ExampleCloudCode';functionName='Bad';mode='proxy';targetUrl='https://example.com';expectedRevision=0}).Status 400 'External proxy rejected'
    Equal (Request 'POST' $registrationPath 'local-service' @{projectId='project-A';moduleName='ExampleCloudCode';functionName='Bad';mode='proxy';targetUrl='http://169.254.169.254/metadata';expectedRevision=0}).Status 400 'Non-loopback proxy rejected'

    Equal (Request 'DELETE' '/__local/modules/project-B/SharedModule/Ping?expectedRevision=2' 'local-service' $null).Status 409 'Module unregister revision conflict'
    Equal (Request 'DELETE' '/__local/modules/project-B/SharedModule/Ping?expectedRevision=1' 'local-service' $null).Status 200 'Module unregister'
    Equal (Request 'POST' $invokeB 'local-player:player-A' @{params=@{}}).Status 404 'Removed module cannot execute'
    $usage = Request 'GET' '/__local/usage' 'local-service' $null
    Equal $usage.Status 200 'Usage accounting'
    if ($usage.Data.cloudSaveWrites -lt 4) { throw 'Cloud Save request count is missing.' }
    Equal (Request 'GET' '/__local/cost-estimate' 'local-service' $null).Data.estimatedVariableCost $null 'No invented rates'
    $priced = Request 'GET' '/__local/cost-estimate?cloudCodePerMillion=1000000&cloudSaveReadPerMillion=1000000&cloudSaveWritePerMillion=1000000' 'local-service' $null
    Equal $priced.Status 200 'Caller supplied cost model'
    Equal $priced.Data.estimatedVariableCost ($priced.Data.counts.cloudCodeRequests + $priced.Data.counts.cloudSaveReads + $priced.Data.counts.cloudSaveWrites) 'Request counts are the only cost input'

    Stop-Mock
    Start-Mock
    $afterRestart = Request 'GET' ($protected + '?keys=state') 'local-service' $null
    Equal $afterRestart.Status 200 'Restart read'
    Equal $afterRestart.Data.results[0].value.rank 2 'Persistence across restart'
    Equal $afterRestart.Data.results[0].writeLock $second.Data.writeLock 'CAS lock persists'
    Equal (Request 'POST' $invokeA 'local-player:player-A' @{params=@{}}).Data.output.game 'A2' 'Module registration survives restart'
    Equal (Request 'POST' '/v1/projects/project-A/modules/ExampleCloudCode/Run' 'local-player:player-A' @{params=@{command=@{level=9}}}).Data.output.received.command.level 9 'Proxy registration survives restart'
    Equal (Request 'POST' $invokeB 'local-player:player-A' @{params=@{}}).Status 404 'Module removal survives restart'
    Write-Output 'PASS: auth, Cloud Save CAS/concurrency/isolation/persistence, multi-project module registration/revision/unregister, static/proxy/unbound, restart, request-cost estimates.'
}
finally {
    Stop-Mock
    Stop-ExampleModule
    $env:UGS_MOCK_PORT = $previousPort
    $env:UGS_MOCK_DATA_PATH = $previousData
    $env:UGS_MOCK_MODULES_PATH = $previousModules
    $env:UGS_MOCK_SERVICE_TOKEN = $previousToken
    $env:EXAMPLE_CLOUD_CODE_PORT = $previousExamplePort
    # Only the unique smoke-owned temporary folder may be removed.
    if ((Test-Path -LiteralPath $sandbox) -and
        $sandbox.StartsWith([IO.Path]::GetFullPath($env:TEMP), [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path $sandbox -Leaf).StartsWith('ugs-mock-smoke-')) {
        Remove-Item -LiteralPath $sandbox -Recurse -Force
    }
}

#Requires -Version 5.1
$ErrorActionPreference = 'Stop'

$repoRoot = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
$repoRoot = [IO.Path]::GetFullPath($repoRoot)
$version = (Get-Content -LiteralPath (Join-Path $repoRoot 'VERSION') -Raw).Trim()
$exeName = "PaperWeatherWidget-v$version-win-x64.exe"

function Invoke-CheckedBuild {
    param(
        [Parameter(Mandatory = $true)][string]$ScriptPath,
        [Parameter(Mandatory = $true)][string]$OutDir
    )
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $ScriptPath -OutputDir $OutDir | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed with exit code $LASTEXITCODE"
    }
    $builtExe = Join-Path $OutDir $exeName
    if (-not (Test-Path -LiteralPath $builtExe -PathType Leaf)) {
        throw "Expected freshly built EXE not found: $builtExe"
    }
    return $builtExe
}

$testDistDir = Join-Path ([IO.Path]::GetTempPath()) ("pww-test-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testDistDir -Force | Out-Null

try {
    Write-Host "=== 1. Clean Isolated Build Verification ==="
    $exePath = Invoke-CheckedBuild -ScriptPath (Join-Path $repoRoot 'build.ps1') -OutDir $testDistDir

    $sumPath = Join-Path $testDistDir 'SHA256SUMS.txt'
    $actualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $exePath).Hash.ToLowerInvariant()
    $sumLine = (Get-Content -LiteralPath $sumPath -Raw).Trim()
    if ($sumLine -ne "$actualHash  $exeName") {
        throw "SHA256SUMS mismatch: expected '$actualHash  $exeName', got '$sumLine'"
    }
    Write-Host "[PASS] Clean isolated build & SHA256 verified ($exeName)"

    Write-Host "`n=== 2. Core Unit Tests (Catalog, Search, Localization, Parser) ==="
    Add-Type -AssemblyName PresentationFramework
    Add-Type -AssemblyName PresentationCore
    Add-Type -AssemblyName WindowsBase
    $asm = [System.Reflection.Assembly]::Load([System.IO.File]::ReadAllBytes($exePath))

    # Catalog count + source integrity + search + unload
    $catalogType = $asm.GetType('PaperWeatherWidget.Services.RegionCatalogService')
    $cat = [Activator]::CreateInstance($catalogType)
    $provinces = $cat.GetProvinces()
    $pCount = $provinces.Count
    $cCount = 0; $dCount = 0
    foreach ($p in $provinces) {
        $cCount += $p.Cities.Count
        foreach ($c in $p.Cities) { $dCount += $c.Districts.Count }
    }
    if ($pCount -ne 34 -or $cCount -ne 370 -or $dCount -ne 2875) {
        throw "Catalog counts mismatch: P=$pCount C=$cCount D=$dCount"
    }
    $srcCatalog = Get-Content -LiteralPath (Join-Path $repoRoot 'data\ChinaRegionCatalog.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($pCount -ne $srcCatalog.provinceCount -or $cCount -ne $srcCatalog.cityCount -or $dCount -ne $srcCatalog.districtCount) {
        throw "Embedded catalog does not match tracked ChinaRegionCatalog.json counts"
    }
    function Assert-RegionRecord($embedded, $source) {
        if ($embedded.Key -cne $source.key -or $embedded.Zh -cne $source.zh -or $embedded.En -cne $source.en -or
            [Math]::Abs($embedded.Lat - $source.lat) -gt 0.00000001 -or [Math]::Abs($embedded.Lon - $source.lon) -gt 0.00000001) {
            throw "Embedded region differs from source: $($source.key)"
        }
        if ($embedded.Key -notmatch '^[0-9]{6}$' -or $embedded.En -notmatch '^[ -~]+$' -or
            -not ($embedded.Lat -ge 3.0 -and $embedded.Lat -le 54.5 -and $embedded.Lon -ge 73.0 -and $embedded.Lon -le 136.0)) {
            throw "Invalid key, English label or coordinate: $($source.key)"
        }
    }
    for ($i = 0; $i -lt $pCount; $i++) {
        $p = $provinces[$i]; $sp = $srcCatalog.provinces[$i]
        Assert-RegionRecord $p $sp
        if ($p.Cities.Count -ne $sp.cities.Count) { throw "City count differs for $($p.Key)" }
        for ($j = 0; $j -lt $p.Cities.Count; $j++) {
            $c = $p.Cities[$j]; $sc = $sp.cities[$j]
            Assert-RegionRecord $c $sc
            if ($c.Districts.Count -ne $sc.districts.Count) { throw "District count differs for $($c.Key)" }
            for ($k = 0; $k -lt $c.Districts.Count; $k++) {
                Assert-RegionRecord $c.Districts[$k] $sc.districts[$k]
            }
        }
    }
    if (-not ($asm.GetManifestResourceNames() -contains 'PaperWeatherWidget.Resources.ThirdPartyNotices.md')) {
        throw "Third-party data notices missing from the single-file EXE"
    }
    Write-Host "[PASS] Embedded region catalog matches tracked source: $pCount provinces, $cCount cities, $dCount districts"

    foreach ($expected in @(
        @{Keys = @('440000','440300','440309'); Zh = '龙华区'; Lat = 22.65738333; Lon = 114.01624167},
        @{Keys = @('440000','440600','440606'); Zh = '顺德区'; Lat = 22.7957; Lon = 113.28492},
        @{Keys = @('310000','310000','310106'); Zh = '静安区'; Lat = 31.2295; Lon = 121.4427}
    )) {
        $d = $cat.FindDistrict($expected.Keys[0], $expected.Keys[1], $expected.Keys[2])
        if ($null -eq $d -or $d.ProvinceKey -ne $expected.Keys[0] -or $d.CityKey -ne $expected.Keys[1] -or $d.Key -ne $expected.Keys[2] -or
            $d.Zh -cne $expected.Zh -or [Math]::Abs($d.Lat - $expected.Lat) -gt 0.00000001 -or
            [Math]::Abs($d.Lon - $expected.Lon) -gt 0.00000001) { throw "Saved location failed to resolve: $($expected.Keys -join '/')" }
    }

    $zhHits = $cat.Search('顺德', 5)
    if ($zhHits.Count -eq 0 -or $zhHits[0].Key -ne '440606') { throw "Chinese search for 顺德 failed" }
    foreach ($search in @(
        @{Term = 'longhua'; Key = '440309'},
        @{Term = 'shunde'; Key = '440606'},
        @{Term = 'jingan'; Key = '310106'}
    )) {
        $hits = $cat.Search($search.Term, 5)
        if ($search.Key -notin $hits.Key) { throw "English/pinyin search for $($search.Term) failed to find $($search.Key)" }
    }
    Write-Host "[PASS] Searches return the intended districts for 顺德, longhua, shunde and jingan"

    $cat.UnloadCatalog()
    if ($cat.IsLoaded) { throw "Catalog did not unload cleanly" }
    Write-Host "[PASS] Catalog unload verified"

    # English mode zero-CJK audit
    $locType = $asm.GetType('PaperWeatherWidget.Services.LocalizationService')
    $uiKeys = @('AppTitle','Settings','Back','Location','SearchPlaceholder','NoSearchResults','RefreshNow','PinTopmost','UnpinTopmost','DrawerCollapse','DrawerExpand','Exit','Province','City','District','Refresh','Theme','ThemeAuto','ThemeLight','ThemeDark','GlassOpacity','GlassAiry','GlassBalanced','GlassRich','ScenePreview','SceneLive','SceneSunny','SceneCloudy','SceneRain','SceneStorm','SceneNight','SceneSnow','Language','Startup','TopmostLabel','On','Off','MoreDetails','LessDetails','MoreSlots','Now','Today','Tomorrow','DayAfterTomorrow','Feels','RainProb','Humidity','Wind','TodayRain','RainNow','Gust','Cloud','Pressure','FiveDayForecast','StateLive','StateRefreshing','StateCached','StateStale','StateFailed','UpdatedPrefix','RefreshFailedHint','OfflineHint','NearTermNone','NearTermPossible','NearTermHeavy','NearTermUnavailable','CreditPrefix')
    foreach ($k in $uiKeys) {
        $txt = $locType::Ui('en', $k)
        if ($locType::ContainsCjk($txt)) { throw "CJK leaked in EN UI key '$k': $txt" }
    }
    foreach ($code in @(0,1,2,3,45,51,61,63,65,71,80,95,99)) {
        $txt = $locType::WeatherConditionText('en', $code, 1, '')
        if ($locType::ContainsCjk($txt)) { throw "CJK leaked in EN weather code ${code}: $txt" }
    }
    Write-Host "[PASS] English localization audit: 0 CJK leaks"

    # WeatherService fixture + slot projection
    $wsType = $asm.GetType('PaperWeatherWidget.Services.WeatherService')
    $ws = [Activator]::CreateInstance($wsType)
    $shunde = $cat.FindDistrict('440000', '440600', '440606')
    $fixtureRes = $ws.FetchWeatherSync($shunde, 'Day0', $true, $true)
    if (-not $fixtureRes.Success -or $null -eq $fixtureRes.Snapshot) { throw "Fixture fetch failed" }
    $slotRes = $ws.TryProjectFromMemoryCache($shunde, 'Day1')
    if ($null -eq $slotRes -or $slotRes.SlotKey -ne 'Day1') { throw "Instant Day1 slot projection failed" }
    $hourRes = $ws.TryProjectFromMemoryCache($shunde, 'Hour+3h')
    if ($null -eq $hourRes -or $hourRes.SlotKey -ne 'Hour+3h') { throw "Instant Hour+3h slot projection failed" }
    Write-Host "[PASS] Weather slot projection (Day0, Day1, Hour+3h) verified from memory cache"

    $referenceTime = [DateTime]::Now
    $clockRule = $wsType.GetMethod('BoundForecastReferenceTime', [System.Reflection.BindingFlags]'NonPublic,Static')
    $nearbyTime = $referenceTime.AddHours(7)
    if ($clockRule.Invoke($null, @($nearbyTime, $referenceTime)) -ne $nearbyTime -or
        $clockRule.Invoke($null, @([DateTime]::MinValue, $referenceTime)) -ne $referenceTime -or
        $clockRule.Invoke($null, @([DateTime]::MaxValue, $referenceTime)) -ne $referenceTime) {
        throw "Forecast reference time is not restricted to a usable window"
    }
    Write-Host "[PASS] Forecast reference time accepts nearby provider times and rejects calendar boundaries"

    Write-Host "`n=== 3. Security Hardening Regression Suite ==="

    # [Medium #1] Bounded response read + cancel + oversize rejection
    $okBytes = [System.Text.Encoding]::UTF8.GetBytes('{"status":"ok"}')
    $okStream = New-Object System.IO.MemoryStream(,$okBytes)
    $okOut = $wsType::ReadBoundedUtf8($okStream, 1024, 5000, $null)
    $okStream.Dispose()
    if ($okOut -ne '{"status":"ok"}') { throw "ReadBoundedUtf8 failed on normal stream" }

    $bigBytes = New-Object byte[] 4096
    $bigStream = New-Object System.IO.MemoryStream(,$bigBytes)
    $oversizeRejected = $false
    try {
        [void]$wsType::ReadBoundedUtf8($bigStream, 1024, 5000, $null)
    } catch {
        if ($_.Exception.InnerException -is [System.IO.InvalidDataException] -or $_.Exception -is [System.IO.InvalidDataException]) {
            $oversizeRejected = $true
        }
    } finally { $bigStream.Dispose() }
    if (-not $oversizeRejected) { throw "ReadBoundedUtf8 did not reject oversized response!" }

    $cancelStream = New-Object System.IO.MemoryStream(,$okBytes)
    $cancelRejected = $false
    try {
        $alwaysCancel = [Func[bool]]{ return $true }
        [void]$wsType::ReadBoundedUtf8($cancelStream, 1024, 5000, $alwaysCancel)
    } catch {
        if ($_.Exception.InnerException -is [System.OperationCanceledException] -or $_.Exception -is [System.OperationCanceledException]) {
            $cancelRejected = $true
        }
    } finally { $cancelStream.Dispose() }
    if (-not $cancelRejected) { throw "ReadBoundedUtf8 did not honor cancellation callback!" }
    Write-Host "[PASS] [M1] Bounded response reader rejects oversized payloads and respects cancellation"

    # [Medium #2] Non-finite & out-of-range temperature rejection + WPF bar safety
    $badJson = '{"current":{"time":"2026-12-01T12:00","temperature_2m":"NaN","apparent_temperature":"Infinity","weather_code":1,"is_day":1},"daily":{"time":["2026-12-01","2026-12-02"],"weather_code":[1,2],"temperature_2m_max":["NaN",18.5],"temperature_2m_min":["-Infinity",11.0],"apparent_temperature_max":[999,18.0],"apparent_temperature_min":[-250,10.0]}}'
    $badBundle = $wsType::ParseOpenMeteo($badJson, $shunde)
    if ($null -eq $badBundle -or $badBundle.Daily.Count -ne 2) { throw "ParseOpenMeteo failed on mixed bad/good payload" }
    if ($null -ne $badBundle.Current.Temp -or $null -ne $badBundle.Current.FeelsLike) { throw "Non-finite current temp was not rejected" }
    if ($null -ne $badBundle.Daily[0].TempMax -or $null -ne $badBundle.Daily[0].TempMin -or $null -ne $badBundle.Daily[0].FeelsMax -or $null -ne $badBundle.Daily[0].FeelsMin) {
        throw "Non-finite or out-of-range daily temp was not rejected"
    }
    if ($badBundle.Daily[1].TempMin -ne 11.0 -or $badBundle.Daily[1].TempMax -ne 18.5) { throw "Valid day temperature corrupted" }

    $mwType = $asm.GetType('PaperWeatherWidget.UI.MainWindow')
    $mBar = $mwType.GetMethod('TryComputeTempBarFractions', [System.Reflection.BindingFlags]'Public,Static')
    foreach ($case in @(
        @([double]::NaN, 15.0, 10.0, 10.0),
        @(10.0, [double]::PositiveInfinity, 10.0, 10.0),
        @(20.0, 10.0, 10.0, 10.0),
        @(10.0, 15.0, 10.0, 0.0),
        @(10.0, 15.0, [double]::NaN, 10.0)
    )) {
        $argsArr = [object[]]@([Nullable[double]]$case[0], [Nullable[double]]$case[1], [double]$case[2], [double]$case[3], [double]0.0, [double]0.0, [double]0.0)
        $ok = $mBar.Invoke($null, $argsArr)
        if ($ok) { throw "TryComputeTempBarFractions accepted invalid input: $($case -join ',')" }
    }
    $validArgs = [object[]]@([Nullable[double]]13.0, [Nullable[double]]16.0, [double]5.0, [double]15.0, [double]0.0, [double]0.0, [double]0.0)
    $validOk = $mBar.Invoke($null, $validArgs)
    if (-not $validOk -or $validArgs[4] -lt 0 -or $validArgs[5] -le 0 -or $validArgs[6] -lt 0) {
        throw "TryComputeTempBarFractions failed on valid temperature range"
    }
    Write-Host "[PASS] [M2] Non-finite & out-of-range temperatures rejected in parser and UI bar math"

    # [Medium #3] Simulated build failure must never accept stale placeholder EXE
    $failTestDir = Join-Path $testDistDir 'fail-sim'
    New-Item -ItemType Directory -Path $failTestDir -Force | Out-Null
    $staleDummy = Join-Path $failTestDir $exeName
    Set-Content -LiteralPath $staleDummy -Value 'not-a-real-exe' -Encoding ASCII
    $failScript = Join-Path $failTestDir 'fail-build.ps1'
    Set-Content -LiteralPath $failScript -Value 'param([string]$OutputDir); exit 42' -Encoding ASCII
    $buildFailedStopped = $false
    try {
        [void](Invoke-CheckedBuild -ScriptPath $failScript -OutDir $failTestDir)
    } catch {
        if ($_.Exception.Message -match 'exit code 42') { $buildFailedStopped = $true }
    }
    if (-not $buildFailedStopped) { throw "Failed build did not halt before loading stale EXE!" }
    Write-Host "[PASS] [M3] Build failure halts immediately and never loads stale EXE"

    # [Low #4] Verify build.ps1 never depends on stale obj\ChinaRegions.tsv.gz
    $buildScriptText = Get-Content -LiteralPath (Join-Path $repoRoot 'build.ps1') -Raw -Encoding UTF8
    if ($buildScriptText -match 'needsCatalogRebuild' -or $buildScriptText -match 'Join-Path \$repoRoot ''obj''') {
        throw "build.ps1 still references legacy obj/ catalog cache!"
    }
    Write-Host "[PASS] [L4] build.ps1 always builds region catalog fresh in an isolated staging dir"

    # [Low #5 & #6] Approved HTTPS URIs, redirect rejection (real loopback test), system proxy preserved
    if (-not $wsType::IsApprovedWeatherUri([Uri]'https://api.open-meteo.com/v1/forecast?latitude=31&longitude=121')) { throw "Approved Open-Meteo URI rejected" }
    if (-not $wsType::IsApprovedWeatherUri([Uri]'https://wttr.in/31,121?format=j1')) { throw "Approved wttr.in URI rejected" }
    foreach ($badUri in @(
        'http://api.open-meteo.com/v1/forecast',
        'https://evil.example/v1/forecast',
        'https://api.open-meteo.com:8443/v1/forecast',
        'https://user:pass@api.open-meteo.com/v1/forecast'
    )) {
        if ($wsType::IsApprovedWeatherUri([Uri]$badUri)) { throw "Unapproved URI accepted: $badUri" }
    }
    $sampleReq = $wsType::CreateWeatherRequest([Uri]'https://api.open-meteo.com/v1/forecast?latitude=31&longitude=121', 5000)
    if ($sampleReq.AllowAutoRedirect) { throw "AllowAutoRedirect was NOT disabled!" }
    if ($sampleReq.AutomaticDecompression -ne [System.Net.DecompressionMethods]::GZip) { throw "Unexpected decompression setting!" }
    if ($null -eq $sampleReq.Proxy -and $null -ne [System.Net.WebRequest]::DefaultWebProxy) {
        throw "System proxy was silently cleared to null!"
    }

    # Loopback HTTP redirect & oversize verification using real HttpListener
    $tcpProbe = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, 0)
    $tcpProbe.Start()
    $loopPort = $tcpProbe.LocalEndpoint.Port
    $tcpProbe.Stop()
    $listener = New-Object System.Net.HttpListener
    $prefix = "http://127.0.0.1:$loopPort/"
    $listener.Prefixes.Add($prefix)
    $listener.Start()
    $targetHits = 0
    $srvJob = [PowerShell]::Create().AddScript({
        param($l)
        $hits = 0
        for ($i = 0; $i -lt 2; $i++) {
            try {
                $ctx = $l.GetContext()
                if ($ctx.Request.RawUrl -eq '/redir') {
                    $ctx.Response.StatusCode = 302
                    $ctx.Response.RedirectLocation = "http://127.0.0.1:$($ctx.Request.Url.Port)/target"
                    $ctx.Response.Close()
                } elseif ($ctx.Request.RawUrl -eq '/target') {
                    $hits++
                    $ctx.Response.StatusCode = 200
                    $ctx.Response.Close()
                } elseif ($ctx.Request.RawUrl -eq '/big') {
                    $ctx.Response.StatusCode = 200
                    $buf = New-Object byte[] 4096
                    $ctx.Response.OutputStream.Write($buf, 0, $buf.Length)
                    $ctx.Response.Close()
                }
            } catch { break }
        }
        return $hits
    }).AddArgument($listener)
    $srvAsync = $srvJob.BeginInvoke()
    try {
        $redirReq = [System.Net.HttpWebRequest][System.Net.WebRequest]::Create("${prefix}redir")
        $redirReq.AllowAutoRedirect = $false
        $redirReq.Proxy = $null
        $redirRejected = $false
        try {
            [void]$wsType::ExecuteValidatedRequest($redirReq, 1024, 5000, $null)
        } catch {
            $redirRejected = $true
        }
        if (-not $redirRejected) { throw "ExecuteValidatedRequest did not reject 302 redirect!" }

        $bigReq = [System.Net.HttpWebRequest][System.Net.WebRequest]::Create("${prefix}big")
        $bigReq.AllowAutoRedirect = $false
        $bigReq.Proxy = $null
        $bigHttpRejected = $false
        try {
            [void]$wsType::ExecuteValidatedRequest($bigReq, 512, 5000, $null)
        } catch {
            $bigHttpRejected = $true
        }
        if (-not $bigHttpRejected) { throw "ExecuteValidatedRequest did not reject oversized HTTP body!" }
    } finally {
        $listener.Stop()
        $resHits = $srvJob.EndInvoke($srvAsync)
        $srvJob.Dispose()
        $listener.Close()
        if ($resHits -and $resHits[0] -gt 0) { throw "Redirect target was dialed ($($resHits[0]) hits)!" }
    }
    Write-Host "[PASS] [L5/L6] Redirect blocked (0 follow-up hits), oversized HTTP rejected, system proxy preserved"

    # [Info #1-#6] Defense-in-depth assertions
    $glassType = $asm.GetType('PaperWeatherWidget.UI.GlassWindowHelper')
    $pinvokes = $glassType.GetMethods([System.Reflection.BindingFlags]'NonPublic,Static') | Where-Object {
        $_.GetCustomAttributes([System.Runtime.InteropServices.DllImportAttribute], $false).Count -gt 0
    }
    if ($pinvokes.Count -lt 5) { throw "Expected 5 P/Invoke methods on GlassWindowHelper" }
    foreach ($mi in $pinvokes) {
        $searchAttrs = $mi.GetCustomAttributes([System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute], $false)
        if ($searchAttrs.Count -eq 0 -or $searchAttrs[0].Paths -ne [System.Runtime.InteropServices.DllImportSearchPath]::System32) {
            throw "Missing System32 DefaultDllImportSearchPaths on $($mi.Name)"
        }
    }

    $setType = $asm.GetType('PaperWeatherWidget.Services.SettingsService')
    $spacedExe = 'C:\Program Files\My Tools\PaperWeatherWidget-v4.2.1-win-x64.exe'
    if (-not $setType::IsStartupCommandMatch("`"$spacedExe`"", $spacedExe)) { throw "Quoted startup match failed" }
    if ($setType::IsStartupCommandMatch("`"C:\evil.exe`" `"$spacedExe`"", $spacedExe)) { throw "Startup substring trick was falsely matched!" }
    if ($setType::IsOwnedByPaperWeather('"C:\Program Files\OtherApp\other.exe"', $spacedExe)) { throw "Foreign Run entry falsely claimed as owned!" }
    if (-not $setType::IsOwnedByPaperWeather('"C:\Users\me\Desktop\PaperWeatherWidget-v4.2.0-win-x64.exe"', $spacedExe)) { throw "Prior PaperWeatherWidget version should be recognized as owned" }

    $oversizeJsonPath = Join-Path $testDistDir 'too-big.json'
    [System.IO.File]::WriteAllBytes($oversizeJsonPath, (New-Object byte[] 2048))
    if ($null -ne $setType::TryReadBoundedText($oversizeJsonPath, 512)) { throw "TryReadBoundedText did not reject oversized local file!" }

    $progType = $asm.GetType('PaperWeatherWidget.Program')
    $mutexName = $progType.GetMethod('BuildSingleInstanceMutexName', [System.Reflection.BindingFlags]'NonPublic,Static').Invoke($null, $null)
    if ($mutexName -notmatch '^Local\\PaperWeatherWidget_v4_SingleInstance_S-1-') { throw "Mutex name does not embed user SID: $mutexName" }

    # Verify PE DllCharacteristics: HIGH_ENTROPY_VA (0x0020) + DYNAMIC_BASE (0x0040) + NX_COMPAT (0x0100)
    $peBytes = [System.IO.File]::ReadAllBytes($exePath)
    $peOff = [BitConverter]::ToInt32($peBytes, 0x3C)
    $dllChars = [BitConverter]::ToUInt16($peBytes, $peOff + 24 + 70)
    if (($dllChars -band 0x0160) -ne 0x0160) {
        throw ("Missing PE hardening flags (DllCharacteristics=0x{0:X4}, expected 0x0160 bits)" -f $dllChars)
    }

    # Verify release EXE ignores --render-shots and writes 0 PNG files
    $renderProbeDir = Join-Path $testDistDir 'render-probe'
    New-Item -ItemType Directory -Path $renderProbeDir -Force | Out-Null
    $rp = Start-Process -FilePath $exePath -ArgumentList '--fixture','--no-tray','--render-shots',$renderProbeDir,'--hold-open-ms','1500' -PassThru -WindowStyle Hidden
    $rp.WaitForExit(5000) | Out-Null
    if (-not $rp.HasExited) { Stop-Process -Id $rp.Id -Force -ErrorAction SilentlyContinue }
    if ((Get-ChildItem -LiteralPath $renderProbeDir -Filter '*.png').Count -ne 0) {
        throw "Release EXE unexpectedly wrote PNG files for --render-shots!"
    }
    Write-Host "[PASS] [Info 1-6] System32 DLL search, startup ownership, bounded local reads, SID mutex, PE HighEntropyVA, release render gate verified"

    Write-Host "`n=== 4. Live Network Check ==="
    $liveRes = $ws.FetchWeatherSync($shunde, 'Day0', $true, $false)
    if ($liveRes.Success) {
        Write-Host "[PASS] Live weather fetch succeeded: $($shunde.Zh) $($liveRes.Snapshot.Temperature)°C via $($liveRes.Snapshot.Source)"
    } else {
        throw "Live weather fetch failed: $($liveRes.ErrorMessage)"
    }

    Write-Host "`n=== 5. Live Process & Memory Footprint Benchmark ==="
    $proc = Start-Process -FilePath $exePath -ArgumentList '--fixture','--no-tray','--hold-open-ms','7000' -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 5
    $children = @(Get-CimInstance Win32_Process | Where-Object { $_.ParentProcessId -eq $proc.Id })
    $p = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
    if ($null -eq $p) { throw "v$version process exited unexpectedly before 5s" }
    $wsMB = [math]::Round($p.WorkingSet64 / 1MB, 2)
    $privMB = [math]::Round($p.PrivateMemorySize64 / 1MB, 2)
    Write-Host "v$version Process Count: $(1 + $children.Count) (Child processes: $($children.Count))"
    Write-Host "v$version Memory (after 5s trim): WorkingSet=${wsMB}MB, Private=${privMB}MB"
    if ($children.Count -gt 0) { throw "Unexpected child process spawned!" }
    $proc.WaitForExit(5000) | Out-Null
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
    Write-Host "[PASS] Single-process zero-PowerShell runtime verified!"
}
finally {
    if (Test-Path -LiteralPath $testDistDir) {
        Remove-Item -LiteralPath $testDistDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

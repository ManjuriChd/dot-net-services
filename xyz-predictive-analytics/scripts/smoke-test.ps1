<#
.SYNOPSIS
    End-to-end check against a running API and a freshly seeded database.
.EXAMPLE
    ./scripts/smoke-test.ps1 -SampleDir ..\..\postgres-db-code\xyz-predictive-analytics\sample-data
#>
param(
    [string]$BaseUrl = "http://localhost:5090",
    [Parameter(Mandatory)][string]$SampleDir
)

$ErrorActionPreference = "Stop"

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }

function Login($email, $password) {
    $session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
    $body = @{ email = $email; password = $password } | ConvertTo-Json
    $result = Invoke-RestMethod "$BaseUrl/api/auth/login" -Method Post -ContentType "application/json" -Body $body -WebSession $session
    [pscustomobject]@{ Token = $result.accessToken; Expires = $result.expiresInSeconds; Role = $result.user.role; Web = $session }
}

function Api($session, $path, $method = "Get", $body = $null) {
    $headers = @{ Authorization = "Bearer $($session.Token)" }
    if ($body) {
        return Invoke-RestMethod "$BaseUrl$path" -Method $method -Headers $headers -ContentType "application/json" -Body ($body | ConvertTo-Json)
    }
    Invoke-RestMethod "$BaseUrl$path" -Method $method -Headers $headers
}

function StatusOf([scriptblock]$call) {
    try { & $call | Out-Null; 200 } catch { [int]$_.Exception.Response.StatusCode }
}

# curl.exe ships with Windows and handles multipart uploads on both Windows PowerShell 5.1 and PowerShell 7.
function UploadStatus($session, $file) {
    curl.exe -s -o NUL -w "%{http_code}" -X POST "$BaseUrl/api/data/upload" `
        -H "Authorization: Bearer $($session.Token)" -F "file=@$file"
}

function Upload($session, $file) {
    $json = curl.exe -s -f -X POST "$BaseUrl/api/data/upload" -H "Authorization: Bearer $($session.Token)" -F "file=@$file"
    if ($LASTEXITCODE -ne 0) { throw "Upload of $file failed" }
    $json | ConvertFrom-Json
}

function WaitForJob($session, $id) {
    for ($i = 0; $i -lt 60; $i++) {
        $job = Api $session "/api/data/uploads/$id"
        if ($job.status -in "completed", "failed") { return $job }
        Start-Sleep -Milliseconds 500
    }
    throw "Import $id did not finish"
}

Step "Sign in as each role"
$admin = Login "admin@xyz.local" "Admin@123"
$manager = Login "manager@xyz.local" "Manager@123"
$user = Login "user@xyz.local" "User@123"
"admin={0} manager={1} user={2}; access token lifetime {3}s" -f $admin.Role, $manager.Role, $user.Role, $admin.Expires

Step "Managers and users cannot upload"
"manager upload -> {0}" -f (UploadStatus $manager (Join-Path $SampleDir "industrial_readings_sample.csv"))
"user upload    -> {0}" -f (UploadStatus $user (Join-Path $SampleDir "industrial_readings_sample.csv"))
"manager admin-summary -> {0}" -f (StatusOf { Api $manager "/api/dashboard/admin-summary" })

Step "Admin uploads CSV"
$name = "industrial_readings_sample.csv"
$job = Upload $admin (Join-Path $SampleDir $name)
$done = WaitForJob $admin $job.id
"{0}: {1}, rows {2}, rejected {3}, readings inserted {4}" -f $name, $done.status, $done.rowsRead, $done.rowsRejected, $done.summary.readingsInserted

Step "Admin dashboard"
$summary = Api $admin "/api/dashboard/admin-summary"
"hasData={0} plants={1} assets={2} sensors={3} readings={4}" -f $summary.hasData, $summary.totals.plants, $summary.totals.assets, $summary.totals.sensors, $summary.totals.readings
"asset health: healthy={0} warning={1} critical={2}" -f $summary.assetHealth.healthy, $summary.assetHealth.warning, $summary.assetHealth.critical

Step "Alarm messages reached every role"
foreach ($s in $admin, $manager, $user) {
    $inbox = Api $s "/api/messages"
    $alarms = @($inbox.messages | Where-Object type -eq "alarm")
    "{0}: {1} unread, {2} alarm message(s); e.g. {3}" -f $s.Role, $inbox.unreadCount, $alarms.Count, ($alarms | Select-Object -First 1).title
}

Step "Operations dashboard and alarm workflow"
$ops = Api $user "/api/dashboard/ops-summary"
$assets = @($ops.assets | ForEach-Object { $_ })
"user sees {0} assets; open alarms critical={1} warning={2}" -f $assets.Count, $ops.openAlarms.critical, $ops.openAlarms.warning
$alarm = (Api $user "/api/alerts?openOnly=true") | ForEach-Object { $_ } | Select-Object -First 1
"user acknowledges -> {0}" -f (Api $user "/api/alerts/$($alarm.id)" Patch @{ status = "acknowledged" }).status
"user resolves     -> {0}" -f (StatusOf { Api $user "/api/alerts/$($alarm.id)" Patch @{ status = "resolved" } })
"manager resolves  -> {0}" -f (Api $manager "/api/alerts/$($alarm.id)" Patch @{ status = "resolved" }).status

Step "Trend data"
$asset = Api $user "/api/assets/$($assets[0].id)"
$sensor = $asset.sensors | ForEach-Object { $_ } | Select-Object -First 1
$trend = Api $user "/api/sensors/$($sensor.id)/readings"
"{0} {1}: {2} readings, latest {3} {4}" -f $asset.asset.code, $sensor.tag, @($trend.readings | ForEach-Object { $_ }).Count, $sensor.latestValue, $sensor.unit

Step "Refresh, logout, re-login"
$refreshed = Invoke-RestMethod "$BaseUrl/api/auth/refresh" -Method Post -WebSession $user.Web
"refresh issued a new token: {0}" -f ($refreshed.accessToken -ne $user.Token)
Invoke-RestMethod "$BaseUrl/api/auth/logout" -Method Post -WebSession $user.Web -Headers @{ Authorization = "Bearer $($refreshed.accessToken)" } | Out-Null
"old token after logout -> {0}" -f (StatusOf { Invoke-RestMethod "$BaseUrl/api/auth/me" -Headers @{ Authorization = "Bearer $($refreshed.accessToken)" } })
$again = Login "user@xyz.local" "User@123"
"re-login issued a new token: {0}" -f ($again.Token -ne $refreshed.accessToken)

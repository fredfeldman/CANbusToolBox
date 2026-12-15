# Talks to a running CANbus Tool Box through its integration API.
#
# Start the server first, in the app (Integration tab, Start) or from the command line:
#     cantoolbox serve --device virtual:demo --dbc samples\demo.dbc
# then run:  powershell -File samples\api-demo.ps1
# The token is read from $env:CTB_TOKEN, or from %APPDATA%\CANbusToolBox\api-token.

$base = if ($env:CTB_URL) { $env:CTB_URL } else { 'http://127.0.0.1:47800/api/v1' }
$token = if ($env:CTB_TOKEN) { $env:CTB_TOKEN } else { (Get-Content (Join-Path $env:APPDATA 'CANbusToolBox\api-token') -Raw).Trim() }
$headers = @{ Authorization = "Bearer $token" }

# Errors come back as problem details: this throws with their detail text.
function Invoke-ToolBox([string]$Method, [string]$Path, $Body) {
    $call = @{ Method = $Method; Uri = $base + $Path; Headers = $headers }
    if ($null -ne $Body) { $call.Body = ($Body | ConvertTo-Json -Compress); $call.ContentType = 'application/json' }
    try {
        # Written out one by one: Windows PowerShell passes a JSON array down the pipeline as a single object.
        Invoke-RestMethod @call | ForEach-Object { $_ }
    } catch [System.Net.WebException] {
        $text = $_.ErrorDetails.Message
        if (-not $text -and $_.Exception.Response) { $text = (New-Object IO.StreamReader($_.Exception.Response.GetResponseStream())).ReadToEnd() }
        $detail = if ($text) { ($text | ConvertFrom-Json).detail } else { $_.Exception.Message }
        throw "$([int]$_.Exception.Response.StatusCode): $detail"
    }
}

$status = Invoke-ToolBox GET '/status'
"Permission $($status.permission), $($status.channels.Count) channel(s), $($status.traceFrames) frames in the trace"

# The latest frames with ID 0C0, decoded with the loaded database.
(Invoke-ToolBox GET '/frames?filter=0C0&limit=3').frames | ForEach-Object { "  $($_.text)  $($_.name)" }

# Signal values.
Invoke-ToolBox GET '/signals?names=EngineSpeed,CoolantTemp' | ForEach-Object { "  $($_.message).$($_.signal) = $($_.text) $($_.unit)" }

# Messages per ID, busiest first.
Invoke-ToolBox GET '/traffic' | Sort-Object count -Descending | Select-Object -First 5 |
    ForEach-Object { '  {0,-4} {1,-12} {2,6} frames, every {3:N1} ms' -f $_.id, $_.name, $_.count, $_.cycleMs }

# Send a frame and a message encoded from signal values (needs the transmit permission).
"  sent $((Invoke-ToolBox POST '/channels/1/frames' @{ frame = '123#1122334455667788' }).sent) frame"
"  sent $((Invoke-ToolBox POST '/channels/1/messages/Status' @{ signals = @{ State = 'Running' } }).text)"

# UDS: read the VIN from the demo ECU; an ECUReset is never allowed through the API.
"  VIN answer: $((Invoke-ToolBox POST '/uds' @{ channel = 1; request = '22 F1 90' }).response)"
try {
    Invoke-ToolBox POST '/uds' @{ channel = 1; request = '11 01' }
} catch {
    "  refused as expected: $_"
}

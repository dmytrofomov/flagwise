# PowerShell 7; run after docker compose up --build -d. Fresh users make each run independent.
# The local Kubernetes cluster listens on 5201-5204: ./demo.ps1 -PortBase 5200
param([int]$PortBase = 5100)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$accounts = "http://127.0.0.1:$($PortBase + 1)"
$posts = "http://127.0.0.1:$($PortBase + 2)"
$reports = "http://127.0.0.1:$($PortBase + 3)"
$moderation = "http://127.0.0.1:$($PortBase + 4)"
# A cold host can take longer for the first writes after every API restarts at once.
$timeoutSec = if ($env:DEMO_TIMEOUT_SEC) { [int]$env:DEMO_TIMEOUT_SEC } else { 3 }

function Invoke-Api([string]$Method, [string]$Url, [string]$UserId, $Body) {
    $headers = @{ 'X-Role' = 'Support' }
    if ($UserId) { $headers['X-User-Id'] = $UserId }
    $params = @{ Method = $Method; Uri = $Url; Headers = $headers; SkipHttpErrorCheck = $true; StatusCodeVariable = 'status'; TimeoutSec = $timeoutSec }
    if ($null -ne $Body) { $params.Body = ($Body | ConvertTo-Json); $params.ContentType = 'application/json' }
    $response = Invoke-RestMethod @params
    [pscustomobject]@{ Status = [int]$status; Body = $response }
}

function Assert-Status($Response, [int]$Expected) {
    if ($Response.Status -ne $Expected) {
        throw "Expected HTTP $Expected, got $($Response.Status): $($Response.Body | ConvertTo-Json -Compress)"
    }
    return $Response.Body
}

function Wait-For([scriptblock]$Condition, [string]$Description) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Description"
}

# Only 401 (user projection) and 404 (post projection) are retryable propagation states.
function Submit-AfterPropagation([string]$Url, [string]$UserId, $Body, [int]$Expected = 201) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        $response = Invoke-Api POST $Url $UserId $Body
        if ($response.Status -eq $Expected) { return $response.Body }
        if ($response.Status -notin 401, 404) { return (Assert-Status $response $Expected) }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for event propagation to $Url; last status $($response.Status)"
}

function Summary([string]$UserId) {
    return (Assert-Status (Invoke-Api GET "$reports/users/$UserId/reports") 200)
}

try {
    foreach ($service in $accounts, $posts, $reports, $moderation) {
        Wait-For {
            try { return (Invoke-Api GET "$service/health/ready").Status -eq 200 }
            catch { return $false }
        } "$service readiness"
    }

    $rules = Assert-Status (Invoke-Api GET "$moderation/rules") 200
    Write-Host "Forum rules v$($rules.version) | $($rules.offlineAssessor)"
    $rules.rules | Format-Table id, title, description -Wrap | Out-Host
    $run = [Guid]::NewGuid().ToString('N')
    $users = @(foreach ($n in 0..7) {
        (Assert-Status (Invoke-Api POST "$accounts/users" '' @{ userName = "demo-$run-$n" }) 201).id
    })
    $author = $users[0]
    $flood = 'https://example.org https://example.org https://example.org'
    $post1 = Submit-AfterPropagation "$posts/posts" $author @{ content = $flood }
    $post2 = Submit-AfterPropagation "$posts/posts" $author @{ content = "More links: $flood" }
    $harmless = Submit-AfterPropagation "$posts/posts" $author @{ content = 'Thanks for the useful discussion.' }
    $bystanderPost = Submit-AfterPropagation "$posts/posts" $users[6] @{ content = 'Hello forum' }

    $rejected = Submit-AfterPropagation "$reports/reports" $users[7] @{ postId = $harmless.id; reason = 'Please review' }
    Wait-For {
        return @((Summary $author).reports | Where-Object { $_.id -eq $rejected.id -and $_.status -eq 'rejected' }).Count -eq 1
    } 'rejected moderation verdict'
    $summary = Summary $author
    if ($summary.distinctReporters -ne 0) { throw 'Rejected report was counted' }
    $verdict = $summary.reports | Where-Object id -eq $rejected.id
    Write-Host "Rejected | $($verdict.explanation)"
    $null = Submit-AfterPropagation "$reports/reports" $users[7] @{ postId = $post1.id; reason = 'Try again' } 409

    $null = Submit-AfterPropagation "$reports/reports" $users[1] @{ postId = $post1.id; reason = 'spam' }
    $null = Submit-AfterPropagation "$reports/reports" $users[1] @{ postId = $post2.id; reason = 'more spam' } 409
    Wait-For { return (Summary $author).distinctReporters -eq 1 } 'accepted moderation verdict'
    $summary = Summary $author
    if ($summary.distinctReporters -ne 1 -or $summary.reports.Count -ne 2) { throw 'Duplicate increased the report count' }
    $verdict = $summary.reports | Where-Object status -eq 'valid'
    if (!$verdict.ruleId -or !$verdict.explanation) { throw 'Accepted verdict has no rule or explanation' }
    Write-Host "Accepted | $($verdict.ruleId) | $($verdict.explanation)"
    Write-Host 'Duplicate rejected (409). The count stays at one.'

    foreach ($n in 2..4) {
        $null = Submit-AfterPropagation "$reports/reports" $users[$n] @{ postId = $post1.id; reason = 'spam' }
    }
    Wait-For { return (Summary $author).distinctReporters -eq 4 } 'four valid reporters'
    $summary = Summary $author
    $user = Assert-Status (Invoke-Api GET "$accounts/users/$author") 200
    if ($summary.distinctReporters -ne 4 -or $summary.thresholdReached -or $user.isBlocked) { throw 'Incorrect state at four reporters' }
    Write-Host 'Four distinct reporters. The account is still active.'

    $null = Submit-AfterPropagation "$reports/reports" $users[5] @{ postId = $post2.id; reason = 'spam' }
    Wait-For {
        $user = Assert-Status (Invoke-Api GET "$accounts/users/$author") 200
        return $user.isBlocked -and $null -ne $user.blockedAtUtc
    } 'Accounts block at the fifth reporter'
    $summary = Summary $author
    if ($summary.distinctReporters -ne 5 -or $summary.reports.Count -ne 6 -or !$summary.thresholdReached) { throw 'Incorrect state at five reporters' }

    # Invalid requests observe projection readiness without creating posts or reports.
    Wait-For {
        $response = Invoke-Api POST "$posts/posts" $author @{ content = ' ' }
        if ($response.Status -eq 403) { return $true }
        $null = Assert-Status $response 400
        return $false
    } 'Posts block projection'
    Wait-For {
        $response = Invoke-Api POST "$reports/reports" $author @{ postId = [Guid]::Empty.ToString(); reason = 'probe' }
        if ($response.Status -eq 403) { return $true }
        $null = Assert-Status $response 404
        return $false
    } 'Reports block projection'
    $null = Assert-Status (Invoke-Api POST "$posts/posts" $author @{ content = 'one more' }) 403
    $null = Assert-Status (Invoke-Api POST "$reports/reports" $author @{ postId = $bystanderPost.id; reason = 'spam' }) 403
    $visible = Assert-Status (Invoke-Api GET "$posts/posts/$($post1.id)") 200
    if ($visible.id -ne $post1.id) { throw 'Existing post disappeared after blocking' }
    Write-Host 'The fifth valid report triggered a block. New posts and reports return 403. Existing posts remain visible.'
}
catch {
    Write-Error $_ -ErrorAction Continue
    exit 1
}

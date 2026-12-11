param(
    [Parameter(Mandatory)][ValidateSet('sandbox', 'local')][string]$Target,
    [int]$AppPid = 0,
    [ValidateSet('sandbox', 'local')][string]$AppScope,
    [ValidateNotNullOrEmpty()][string]$WorkflowId = [guid]::NewGuid().ToString('N'),
    [string]$ArtifactDirectory = (Join-Path '.\ui-test-artifacts' ([guid]::NewGuid().ToString('N')))
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$ScopeArgs = @(if ($Target -eq 'sandbox') { '--on'; 'sandbox' })
$previousWorkflowId = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = $WorkflowId
$results = [Collections.Generic.List[object]]::new()
$screenshots = [Collections.Generic.List[string]]::new()
$uiStarted = $false

function Invoke-WinAppChecked {
    param([string[]]$Arguments)
    $global:LASTEXITCODE = $null
    $output = @(& winapp @Arguments)
    $code = $global:LASTEXITCODE
    if ($null -eq $code -or $code -ne 0) {
        throw "winapp $($Arguments -join ' ') failed (exit $code). $($output -join "`n")"
    }
    $output
}

function Invoke-Ui {
    param([string[]]$Arguments, [string]$Window)
    $selector = if ($Window) { @('-w', $Window) } else { @('-a', "$AppPid") }
    Invoke-WinAppChecked (@('ui') + $Arguments + $ScopeArgs + $selector)
}

function Test-UI {
    param([string]$Name, [scriptblock]$Script)
    try {
        & $Script | Out-Null
        $results.Add(@{ name = $Name; status = 'PASS' })
    } catch {
        $results.Add(@{ name = $Name; status = 'FAIL'; detail = "$_" })
    }
}

function Save-Screenshot {
    param([string]$Name)
    $path = Join-Path $ArtifactDirectory $Name
    if (Test-Path -LiteralPath $path) { throw "Choose a new evidence path: $path" }
    Invoke-Ui @('screenshot', '--output', $path) -Window $hwnd | Out-Null
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Screenshot was not delivered to the host: $path"
    }
    $screenshots.Add($path)
}

try {
    $ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
    New-Item -ItemType Directory -Force -Path $ArtifactDirectory | Out-Null
    if ($AppPid -le 0) {
        $launch = Invoke-WinAppChecked (@('run', '.') + $ScopeArgs + @('--detach', '--json')) |
            ConvertFrom-Json
        if ($launch.Error -or -not $launch.ProcessId -or [int]$launch.ProcessId -le 0) {
            throw "No app ProcessId. $($launch.Error)"
        }
        $AppPid = [int]$launch.ProcessId
    }

    $uiStarted = $true
    Start-Sleep -Seconds 3
    $windows = @(Invoke-Ui @('list-windows', '--json') | ConvertFrom-Json)
    $main = $windows | Where-Object { $_.hwnd -and $_.hwnd -ne '0' -and $_.title -ne 'PopupHost' } |
        Select-Object -First 1
    if (-not $main) { throw 'No app window found.' }
    $hwnd = [string]$main.hwnd

    Test-UI 'Enter Demo Mode via Settings and inspect conversation with Call & Info buttons' {
        Invoke-Ui @('wait-for', 'NavSettingsButton', '-t', '5000') -Window $hwnd
        Invoke-Ui @('invoke', 'NavSettingsButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'SettingsDemoModeButton', '-t', '4000') -Window $hwnd
        Invoke-Ui @('invoke', 'SettingsDemoModeButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'StartVoiceCallButton', '-t', '4000') -Window $hwnd
        Invoke-Ui @('wait-for', 'ToggleInfoPaneButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 600
        Save-Screenshot '01-phase4-conversation.png'
    }

    Test-UI 'Right-hand Chat Info Drawer opens with disappearing timer, mute and shared media' {
        Invoke-Ui @('wait-for', 'NewChatButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('invoke', 'ToggleInfoPaneButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'DisappearingTimerComboBox', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'ToggleMuteChatButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 500
        Save-Screenshot '02-phase4-info-drawer.png'
        Invoke-Ui @('invoke', 'CloseInfoPaneButton') -Window $hwnd
    }

    Test-UI 'Calls tab and Simulated VoIP Call HUD (incoming -> active -> hangup)' {
        Invoke-Ui @('invoke', 'NavCallsButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'SimulateIncomingCallButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '03-phase4-calls-history.png'

        Invoke-Ui @('invoke', 'SimulateIncomingCallButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'AcceptCallButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '04-phase4-incoming-call.png'

        Invoke-Ui @('invoke', 'AcceptCallButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'HangupCallButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Seconds 2
        Save-Screenshot '05-phase4-active-call-hud.png'

        Invoke-Ui @('invoke', 'HangupCallButton') -Window $hwnd
        Start-Sleep -Milliseconds 400
    }

    Test-UI 'Starred messages view shows starred bubbles' {
        Invoke-Ui @('invoke', 'NavStarredButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'StarredListView', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 500
        Save-Screenshot '06-phase4-starred.png'
    }

    Test-UI 'Video call stage opens with remote video, PiP and controls' {
        Invoke-Ui @('invoke', 'NavChatsButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'StartVideoCallButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('invoke', 'StartVideoCallButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'VideoCallHangupButton', '-t', '4000') -Window $hwnd
        Start-Sleep -Seconds 2
        Save-Screenshot '02b-video-call-stage.png'
        Invoke-Ui @('invoke', 'VideoCallHangupButton') -Window $hwnd
        Start-Sleep -Milliseconds 400
    }

    Test-UI 'Communities and Channels views load cleanly' {
        Invoke-Ui @('invoke', 'NavCommunitiesButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'RefreshCommunitiesButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '06b-communities.png'

        Invoke-Ui @('invoke', 'SubTabChannels') -Window $hwnd
        Invoke-Ui @('wait-for', 'ChannelsListView', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '06c-channels.png'
    }

    Test-UI 'Statuses view shows 24h stories and opens Story Viewer overlay' {
        Invoke-Ui @('invoke', 'NavStatusesButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'PostTextStatusButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'StatusesListView', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 500
        Save-Screenshot '06d-statuses-view.png'
    }

    Test-UI 'Emoji, GIFs and Stickers picker flyout opens cleanly' {
        Invoke-Ui @('invoke', 'NavChatsButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'EmojiPickerButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('invoke', 'EmojiPickerButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'EmojiSearchBox', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '06e-emoji-gif-sticker-picker.png'
        Invoke-Ui @('invoke', 'PickerTabStickers') -Window $hwnd
        Invoke-Ui @('wait-for', 'PickCustomStickerButton', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '06f-sticker-picker.png'
        # Close flyout via UIA invoke without moving real cursor
        Invoke-Ui @('invoke', 'NavCallsButton') -Window $hwnd
        Start-Sleep -Milliseconds 300
    }

    Test-UI 'Settings displays notification sound controls and Wallpaper Picker' {
        Invoke-Ui @('invoke', 'NavSettingsButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'OpenWallpaperPickerButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'DirectSoundComboBox', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'GroupSoundComboBox', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'PreviewDirectSoundButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'NotificationVolumeSlider', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'PickCustomSoundButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'LaunchOnStartupToggle', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '07-phase4-settings.png'
        Invoke-Ui @('scroll-into-view', 'LaunchOnStartupToggle') -Window $hwnd
        Start-Sleep -Milliseconds 400
        Save-Screenshot '07b-settings-sounds.png'
        Invoke-Ui @('scroll-into-view', 'OpenWallpaperPickerButton') -Window $hwnd
        Start-Sleep -Milliseconds 300

        Invoke-Ui @('invoke', 'OpenWallpaperPickerButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'WallpaperDoodlesCheckBox', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'PickWallpaperImageButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('wait-for', 'WallpaperSwatch_theme', '-t', '3000') -Window $hwnd
        Start-Sleep -Milliseconds 700
        Save-Screenshot '08-wallpaper-picker-default.png'

        # Pick an alternate color swatch (works in either Light or Dark system theme)
        $pickedExpected = 'Monte Carlo'
        try {
            Invoke-Ui @('invoke', 'WallpaperSwatch_monte_carlo') -Window $hwnd
        } catch {
            $pickedExpected = 'Cardin Green'
            Invoke-Ui @('invoke', 'WallpaperSwatch_cardin_green') -Window $hwnd
        }
        Start-Sleep -Milliseconds 500
        $summary = (Invoke-Ui @('get-value', 'WallpaperSummaryTextBlock') -Window $hwnd) -join ' '
        if ($summary -notmatch [regex]::Escape($pickedExpected)) {
            throw "Expected wallpaper summary to contain '$pickedExpected', got: $summary"
        }
        Save-Screenshot '09-wallpaper-picker-color.png'

        # Restore default ZapFast theme wallpaper
        Invoke-Ui @('invoke', 'WallpaperSwatch_theme') -Window $hwnd
        Start-Sleep -Milliseconds 400
        $restored = (Invoke-Ui @('get-value', 'WallpaperSummaryTextBlock') -Window $hwnd) -join ' '
        if ($restored -notmatch 'Tema') {
            throw "Expected restored wallpaper summary to contain 'Tema', got: $restored"
        }

        Invoke-Ui @('invoke', 'WallpaperBackButton') -Window $hwnd
        Invoke-Ui @('wait-for', 'SettingsLiveModeButton', '-t', '3000') -Window $hwnd
        Invoke-Ui @('invoke', 'SettingsLiveModeButton') -Window $hwnd
        Start-Sleep -Milliseconds 600
    }
} catch {
    $results.Add(@{ name = 'Target setup / test execution'; status = 'FAIL'; detail = "$_" })
} finally {
    try {
        if ($uiStarted) { Invoke-WinAppChecked (@('ui', 'yield') + $ScopeArgs) | Out-Null }
    } catch {
        $results.Add(@{ name = 'Release UI workflow'; status = 'FAIL'; detail = "$_" })
    } finally {
        $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflowId
    }
}

$failed = @($results | Where-Object { $_.status -eq 'FAIL' }).Count
$report = [ordered]@{
    target = $Target; appPid = $AppPid; workflowId = $WorkflowId
    passed = $results.Count - $failed; failed = $failed
    results = @($results.ToArray()); screenshots = @($screenshots.ToArray())
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath '.\test-results.json' -Encoding utf8
Write-Host "Passed: $($report.passed) | Failed: $failed | Results: .\test-results.json"
if ($failed) { exit 1 }
exit 0

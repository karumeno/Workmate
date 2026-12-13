[CmdletBinding()]
param(
    [ValidateSet('Block', 'Unblock', 'Status')]
    [string]$Mode = 'Block'
)

$ErrorActionPreference = 'Stop'
$ruleGroup = 'Workmate temporary network block'

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '请右键使用“以管理员身份运行 PowerShell”，然后再次执行此脚本。'
    }
}

function Get-ManagedRules {
    @(Get-NetFirewallRule -Group $ruleGroup -ErrorAction SilentlyContinue)
}

if ($Mode -eq 'Status') {
    $rules = Get-ManagedRules
    if ($rules.Count -eq 0) {
        Write-Host '当前没有由本脚本创建的联网阻止规则。'
        return
    }
    $rules | Get-NetFirewallApplicationFilter | Select-Object Program
    return
}

Assert-Administrator

if ($Mode -eq 'Unblock') {
    $rules = Get-ManagedRules
    if ($rules.Count -gt 0) {
        $rules | Remove-NetFirewallRule
        Write-Host "已恢复联网，删除规则数：$($rules.Count)。"
    }
    else {
        Write-Host '没有找到需要删除的联网阻止规则。'
    }
    return
}

$processes = @(Get-Process -Name 'Workmate', 'Workmate', 'Workmate.App' -ErrorAction SilentlyContinue |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_.Path) })
if ($processes.Count -eq 0) {
    throw '没有找到正在运行的 Workmate。'
}

$paths = @($processes.Path | Sort-Object -Unique)
foreach ($programPath in $paths) {
    $normalizedPath = [IO.Path]::GetFullPath($programPath).ToLowerInvariant()
    $hashBytes = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($normalizedPath))
    $shortHash = [Convert]::ToHexString($hashBytes).Substring(0, 12)
    $displayName = "Workmate 禁止联网 [$shortHash]"
    Get-NetFirewallRule -DisplayName $displayName -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    $matchingPids = ($processes | Where-Object { $_.Path -eq $programPath }).Id -join ','
    New-NetFirewallRule `
        -DisplayName $displayName `
        -Group $ruleGroup `
        -Description "临时阻止启动时进程 PID $matchingPids 所在程序路径的出站联网。" `
        -Direction Outbound `
        -Action Block `
        -Program $programPath `
        -Profile Any `
        -Protocol Any `
        -Enabled True | Out-Null
    Write-Host "已禁止联网：$programPath（当前PID：$matchingPids）"
}

Write-Host '提示：规则按可执行文件路径生效，不是按PID生效。运行 -Mode Unblock 可恢复联网。'

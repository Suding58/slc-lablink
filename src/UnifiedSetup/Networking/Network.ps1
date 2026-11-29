$ErrorActionPreference = 'Stop'
$choice = $env:CLASSROOM_SETUP_NETWORK | ConvertFrom-Json
$index = [int]$choice.Index
$snapshot = $env:CLASSROOM_SETUP_SNAPSHOT
$operation = $env:CLASSROOM_SETUP_OPERATION
$rules = @(
    @{ Name='ClassroomControl.Server.TCP'; Protocol='TCP'; Port=[int]$choice.Port },
    @{ Name='ClassroomControl.Media.UDP'; Protocol='UDP'; Port=8189 },
    @{ Name='ClassroomControl.Discovery.UDP'; Protocol='UDP'; Port=55001 }
)
function Set-LabFirewall([string[]]$interfaceAliases, [switch]$preserveInterfaces) {
    foreach ($entry in $rules) {
        $current = Get-NetFirewallRule -Name $entry.Name -ErrorAction SilentlyContinue
        $scope = @{
            Protocol=$entry.Protocol; LocalPort=$entry.Port; LocalAddress='Any'
            RemoteAddress='LocalSubnet'; InterfaceAlias=$interfaceAliases
        }
        if ($current) {
            if ($preserveInterfaces) {
                $scope.InterfaceAlias = @(($current | Get-NetFirewallInterfaceFilter).InterfaceAlias)
            }
            Set-NetFirewallRule -Name $entry.Name @scope
        } else {
            New-NetFirewallRule -Name $entry.Name -DisplayName $entry.Name -Direction Inbound -Action Allow @scope | Out-Null
        }
    }
}

if ($operation -eq 'discovery') {
    $current = Get-NetFirewallRule -Name $rules[0].Name -ErrorAction SilentlyContinue
    if ($current) {
        $interfaces = @(($current | Get-NetFirewallInterfaceFilter).InterfaceAlias)
    } else {
        $interfaces = @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $choice.Address -ErrorAction SilentlyContinue |
            Select-Object -ExpandProperty InterfaceAlias -Unique)
    }
    if ($interfaces.Count -eq 0) { throw 'The LAN adapter for the installed classroom could not be identified.' }
    Set-LabFirewall $interfaces -preserveInterfaces
    return
}

$adapter = Get-NetAdapter -InterfaceIndex $index
$alias = $adapter.Name

switch ($operation) {
    'snapshot' {
        $original = @{
            id = $adapter.InterfaceGuid.ToString()
            rules = @($rules.Name | Where-Object { Get-NetFirewallRule -Name $_ -ErrorAction SilentlyContinue })
        }
        $original.ruleScopes = @(foreach ($name in $original.rules) {
            $rule = Get-NetFirewallRule -Name $name
            $port = $rule | Get-NetFirewallPortFilter
            $address = $rule | Get-NetFirewallAddressFilter
            $interfaces = $rule | Get-NetFirewallInterfaceFilter
            @{
                name = $name
                protocol = $port.Protocol
                localPort = @($port.LocalPort)
                localAddress = @($address.LocalAddress)
                remoteAddress = @($address.RemoteAddress)
                interfaceAlias = @($interfaces.InterfaceAlias)
            }
        })
        $original | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $snapshot -Encoding UTF8
    }
    'restore' {
        $original = Get-Content -LiteralPath $snapshot -Raw | ConvertFrom-Json
        if ($original.id -ne $adapter.InterfaceGuid.ToString()) { throw 'The selected adapter changed.' }
        foreach ($name in $rules.Name) {
            if ($name -notin $original.rules) {
                Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
            }
        }
        foreach ($saved in $original.ruleScopes) {
            $scope = @{
                Protocol = $saved.protocol
                LocalPort = @($saved.localPort)
                LocalAddress = @($saved.localAddress)
                RemoteAddress = @($saved.remoteAddress)
                InterfaceAlias = @($saved.interfaceAlias)
            }
            Set-NetFirewallRule -Name $saved.name @scope
        }
    }
    'firewall' {
        $original = Get-Content -LiteralPath $snapshot -Raw | ConvertFrom-Json
        if ($original.id -ne $adapter.InterfaceGuid.ToString()) { throw 'The selected adapter changed.' }
        $currentAddress = Get-NetIPAddress -InterfaceIndex $index -AddressFamily IPv4 -IPAddress $choice.Address -ErrorAction SilentlyContinue
        if ($currentAddress.AddressState -ne 'Preferred') { throw 'The selected LAN address is no longer available.' }
        Set-LabFirewall @($alias)
    }
    default { throw 'Unrecognized network operation.' }
}

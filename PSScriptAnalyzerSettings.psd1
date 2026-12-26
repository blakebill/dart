@{
    # Enforce all Error and Warning rules across scripts/
    Severity = @('Error', 'Warning')

    # Build/release/test helper scripts intentionally emit colored console
    # status output via Write-Host.
    ExcludeRules = @(
        'PSAvoidUsingWriteHost'
    )
}

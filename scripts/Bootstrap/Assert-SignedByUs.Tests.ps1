# Pester tests (Pester 5+) for .github/scripts/Assert-SignedByUs.ps1, the check every workflow
# runs on what it signed before it uploads anything. Signatures are mocked: what is verified is
# what the check lets through.
#
# This file MUST remain pure ASCII (PS 5.1 reads BOM-less files as ANSI).

BeforeAll {
    $script:check = Join-Path $PSScriptRoot '..\..\.github\scripts\Assert-SignedByUs.ps1'

    function New-Signature {
        param([string]$Status = 'Valid', [string]$Subject = 'CN=glueckkanja AG, O=glueckkanja AG, C=DE', [switch]$NoTimestamp)
        return [pscustomobject]@{
            Status                 = $Status
            SignerCertificate      = [pscustomobject]@{ Subject = $Subject; Thumbprint = '0123456789ABCDEF' }
            TimeStamperCertificate = $(if ($NoTimestamp) { $null } else { [pscustomobject]@{ Subject = 'CN=TSA' } })
        }
    }
}

Describe 'Assert-SignedByUs' {
    BeforeEach { Mock Write-Host { } }

    It 'returns one signature per file when all are ours' {
        Mock Get-AuthenticodeSignature { New-Signature }
        @(& $script:check -Path 'a.exe', 'b.dll').Count | Should -Be 2
        Should -Invoke Get-AuthenticodeSignature -Times 2 -Exactly
    }

    It 'fails for <Case>' -TestCases @(
        @{ Case = 'an unsigned file'; Given = @{ Status = 'NotSigned' }; Message = "*b.dll: signature status is 'NotSigned'*" }
        @{ Case = 'a signature without timestamp'; Given = @{ NoTimestamp = $true }; Message = '*b.dll: the signature carries no RFC-3161 timestamp*' }
        @{ Case = 'a look-alike publisher'; Given = @{ Subject = 'CN=x, O=glueckkanja AG Holding, C=DE' }; Message = "*b.dll: signed by 'CN=x, O=glueckkanja AG Holding, C=DE'*" }
    ) {
        Mock Get-AuthenticodeSignature { New-Signature }
        Mock Get-AuthenticodeSignature { New-Signature @Given } -ParameterFilter { $FilePath -eq 'b.dll' }
        { & $script:check -Path 'a.exe', 'b.dll' } | Should -Throw $Message
    }
}

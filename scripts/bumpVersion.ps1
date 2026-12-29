function UpdateVersionAndReleaseNotes {
    param (
        [Parameter(Mandatory=$true)]
        [PSCustomObject]$ReleaseNotesResult,

        [Parameter(Mandatory=$true)]
        [string]$XmlFilePath
    )

    # Load XML
    $xmlContent = New-Object XML
    $xmlContent.Load($XmlFilePath)

    # Update VersionPrefix and PackageReleaseNotes
    $versionPrefixElement = $xmlContent.SelectSingleNode("//VersionPrefix")
    $versionPrefixElement.InnerText = $ReleaseNotesResult.Version

    # nuget.org rejects packages whose release notes are longer than 35,000 characters,
    # so long notes ship as their summary paragraph plus a link to the full notes.
    $notes = $ReleaseNotesResult.ReleaseNotes
    if ($notes.Length -gt 35000) {
        $summary = ($notes -split "\r?\n\r?\n", 2)[0].Trim()
        $notes = "$summary`n`nFull release notes: https://github.com/akkadotnet/akka.net/releases/tag/$($ReleaseNotesResult.Version)"
    }

    $packageReleaseNotesElement = $xmlContent.SelectSingleNode("//PackageReleaseNotes")
    $packageReleaseNotesElement.InnerText = $notes

    # Save the updated XML
    $xmlContent.Save($XmlFilePath)
}

# Usage example:
# $notes = Get-ReleaseNotes -MarkdownFile "$PSScriptRoot\RELEASE_NOTES.md"
# $propsPath = Join-Path -Path (Get-Item $PSScriptRoot).Parent.FullName -ChildPath "Directory.Build.props"
# UpdateVersionAndReleaseNotes -ReleaseNotesResult $notes -XmlFilePath $propsPath

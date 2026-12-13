#requires -Version 7.4
param(
    [Parameter(Mandatory)] [System.Collections.IDictionary] $Assets,
    [Parameter(Mandatory)] [System.Collections.IDictionary] $Dependencies,
    [Parameter(Mandatory)] [string] $Package
)
$ErrorActionPreference = 'Stop'

# Standard MIT terms from Microsoft.NETCore.App.Runtime's LICENSE.TXT.
# The package's own .nuspec supplies the copyright notice.
$mitTerms = @'
Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
'@

foreach ($library in $Dependencies.libraries.GetEnumerator()) {
    $packagePath = switch ($library.Value.type) {
        'package' { $library.Value.path }
        'runtimepack' { $library.Key.Substring('runtimepack.'.Length).ToLowerInvariant() }
    }
    if (-not $packagePath) { continue }

    $location = foreach ($folder in $Assets.packageFolders.Keys) {
        $candidate = Join-Path $folder $packagePath
        if (Test-Path -LiteralPath $candidate -PathType Container) {
            $candidate
            break
        }
    }
    if (-not $location) { throw "Unable to locate $packagePath in the NuGet package folders." }

    $notices = @(Get-ChildItem -LiteralPath $location -File | Where-Object {
        $_.Name -match '^(license|notice|third[-_. ]?party[-_. ]?notices?)(\..+)?$' -or $_.Extension -eq '.nuspec'
    })
    if (-not $notices.Count) { throw "No package notices or metadata found for $packagePath." }
    $noticeFolder = Join-Path $Package "ThirdParty/$packagePath"
    New-Item -ItemType Directory -Path $noticeFolder -Force | Out-Null
    Copy-Item -LiteralPath $notices.FullName -Destination $noticeFolder

    if ($notices.Name -match '^license(\..+)?$') { continue }
    $spec = $notices | Where-Object Extension -eq '.nuspec'
    if (-not $spec) { throw "Missing license and .nuspec for $packagePath." }
    $metadata = ([xml](Get-Content -LiteralPath $spec.FullName -Raw)).package.metadata
    if ($metadata.license.type -ne 'expression' -or $metadata.license.InnerText -cne 'MIT' -or
        [string]::IsNullOrWhiteSpace($metadata.copyright)) {
        throw "Review the license and attribution for $packagePath before packaging."
    }

    $copyright = $metadata.copyright.Trim()
    if ($copyright -notmatch '^(Copyright|©|\(c\))') { $copyright = "Copyright (c) $copyright" }
    "The MIT License (MIT)`n`n$copyright`n`n$mitTerms" |
        Set-Content -LiteralPath (Join-Path $noticeFolder 'LICENSE.txt') -Encoding utf8
}

# The crates.io 0.1.0 release predates the Apache-2.0 license and the v10 C API.
# Fetch only the pinned source. Upstream also stores over a gigabyte of unrelated models.
$ErrorActionPreference = 'Stop'
$revision = '388ffb2eb7d3ba39d9c6b39272f2d6a47b1dc454'
$root = Join-Path (Split-Path -Parent $PSScriptRoot) '.artifacts/tinyasr'
$source = Join-Path $root $revision
if (-not (Test-Path -LiteralPath $source)) {
    $staging = Join-Path $root ([Guid]::NewGuid().ToString('N'))
    git -c advice.detachedHead=false clone --quiet --depth=1 --filter=blob:none --sparse --revision=$revision https://github.com/dkaraush/tinyasr.git $staging
    if ($LASTEXITCODE) { throw 'Cannot fetch the pinned TinyASR revision. Git 2.49 or newer is required.' }
    git -C $staging sparse-checkout set src
    if ($LASTEXITCODE) { throw 'Cannot extract TinyASR source.' }
    [IO.Directory]::Move($staging, $source)
}
$untracked = git -C $source ls-files --others --exclude-standard
if ($LASTEXITCODE -or $untracked) { throw 'Unexpected files in the TinyASR source cache.' }
git -C $source diff --quiet $revision
if ($LASTEXITCODE) { throw 'Cached TinyASR source does not match the pinned revision.' }
# The upstream library has no Cargo dependencies. Build its C API as a DLL for P/Invoke.
cargo rustc --manifest-path (Join-Path $source 'Cargo.toml') --target-dir $root --target x86_64-pc-windows-msvc --offline --release --lib --crate-type cdylib --features c-api
if ($LASTEXITCODE) { throw 'Building TinyASR requires Rust 1.89 or newer and the MSVC x64 build tools.' }

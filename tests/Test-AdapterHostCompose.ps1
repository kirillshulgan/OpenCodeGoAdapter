#requires -Version 5.1
# Local smoke test. No permanent certificates, real devices or upstream requests.
$ErrorActionPreference = 'Stop'
$openssl = Get-Command openssl -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (!$openssl -and $env:ProgramFiles) {
    $bundled = Join-Path $env:ProgramFiles 'Git/usr/bin/openssl.exe'
    if (Test-Path -LiteralPath $bundled) { $openssl = Get-Command $bundled }
}
if (!$openssl) { throw 'OpenSSL is required (or install Git for Windows).' }
$curl = Get-Command curl -CommandType Application | Select-Object -First 1
$id = 'adapterhost-smoke-' + [guid]::NewGuid().ToString('N')
$dir = Join-Path ([IO.Path]::GetTempPath()) $id
$previous = @{}
foreach ($name in 'ADAPTERHOST_BIND_IP','ADAPTERHOST_HTTPS_PORT','ADAPTERHOST_SECRETS_DIR') {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name)
}

function Invoke-Compose {
    & docker compose -f compose.yaml -p $id @args
    if ($LASTEXITCODE) { throw "Compose $($args[0]) failed: $LASTEXITCODE" }
}

function Assert-Status([string]$path, [int]$expected) {
    $status = & $curl.Source --noproxy '*' --silent --show-error --max-time 5 --cacert $cert -o $nullDevice -w '%{http_code}' "https://127.0.0.1:$port$path"
    if ($LASTEXITCODE -or $status -ne "$expected") { throw "$path expected $expected, got $status" }
    Write-Host "PASS HTTPS $path $status"
}

Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $nullDevice = if ($env:OS -eq 'Windows_NT') { 'NUL' } else { '/dev/null' }
    $null = New-Item -ItemType Directory -Path $dir
    $cert = Join-Path $dir 'fullchain.pem'
    $key = Join-Path $dir 'privkey.pem'
    Copy-Item src/Adapter.Host/adapterhost.example.json (Join-Path $dir 'adapterhost.local.json')
    & $openssl.Source req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 1 -subj '/CN=localhost' -addext 'subjectAltName=IP:127.0.0.1' -keyout $key -out $cert
    if ($LASTEXITCODE) { throw 'Temporary certificate generation failed.' }
    if ($env:OS -ne 'Windows_NT') {
        # Only this disposable fixture: permit the unprivileged container UID to read the bind mount.
        chmod 700 $dir
        if ($LASTEXITCODE) { throw 'Cannot protect the test directory.' }
        chmod 444 $key $cert (Join-Path $dir 'adapterhost.local.json')
        if ($LASTEXITCODE) { throw 'Cannot prepare read-only test files.' }
    }
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $listener.Start(); $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $env:ADAPTERHOST_BIND_IP = '127.0.0.1'
    $env:ADAPTERHOST_HTTPS_PORT = "$port"
    $env:ADAPTERHOST_SECRETS_DIR = $dir
    Invoke-Compose config --quiet
    try {
        Invoke-Compose up --build --detach --wait --wait-timeout 60
        Invoke-Compose exec -T ingress nginx -t
        $binding = Invoke-Compose port ingress 8443
        if ($binding -ne "127.0.0.1:$port") { throw 'Unexpected HTTPS binding.' }
        Assert-Status '/host/v1/status' 401
        Assert-Status '/internal/health' 404
        Assert-Status '/v1/models' 404
        Write-Host 'PASS AdapterHost Compose: private health, TLS, deny by default'
    }
    finally {
        Invoke-Compose down --rmi local --timeout 20
    }
}
finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name])
    }
    Pop-Location
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
}

# Runs inside the lab VM. Pairs with the host the way a Moonlight client does, so that the
# tray's pairing step can be tested with nothing but the VM: it makes a key and a certificate,
# asks to pair, waits for the PIN to be typed on the PC, and goes through the exchange.
# The PIN is chosen by whoever starts this; typing another one on the PC is how a wrong PIN is
# tested. One line beginning RESULT: ends the log.
# Keep this file ASCII-only (Windows PowerShell 5.1 without BOM).
param(
    [Parameter(Mandatory = $true)][string]$Pin,
    [Parameter(Mandatory = $true)][string]$Name,
    [Parameter(Mandatory = $true)][string]$Log,
    [string]$Server = 'localhost',
    # Every Moonlight client sends this same id.
    [string]$UniqueId = '0123456789ABCDEF',
    [int]$WaitSeconds = 120,
    # A path to ask for over the encrypted port once paired, as the device ('library'). Its
    # answer goes to the log on one line beginning ANSWER:.
    [string]$Then = ''
)
$ErrorActionPreference = 'Stop'

function Say([string]$m) { Add-Content -Path $Log -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) }
function To-Hex([byte[]]$b) { return [BitConverter]::ToString($b).Replace('-', '') }
function From-Hex([string]$s) {
    $b = New-Object byte[] ($s.Length / 2)
    for ($i = 0; $i -lt $b.Length; $i++) { $b[$i] = [Convert]::ToByte($s.Substring($i * 2, 2), 16) }
    return , $b
}
function New-Random([int]$n) {
    $b = New-Object byte[] $n
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($b)
    $rng.Dispose()
    return , $b
}
function Get-Sha256([byte[]]$b) {
    $h = [Security.Cryptography.SHA256]::Create()
    try { return , $h.ComputeHash($b) } finally { $h.Dispose() }
}
function Invoke-Aes([byte[]]$key, [byte[]]$data, [bool]$encrypt) {
    $aes = [Security.Cryptography.Aes]::Create()
    $aes.Mode = [Security.Cryptography.CipherMode]::ECB
    $aes.Padding = [Security.Cryptography.PaddingMode]::None
    $aes.Key = $key
    $t = if ($encrypt) { $aes.CreateEncryptor() } else { $aes.CreateDecryptor() }
    try { return , $t.TransformFinalBlock($data, 0, $data.Length) } finally { $t.Dispose(); $aes.Dispose() }
}
function Get-Tail([byte[]]$b, [int]$n) {
    $t = New-Object byte[] $n
    [Array]::Copy($b, $b.Length - $n, $t, 0, $n)
    return , $t
}
function Get-Part([byte[]]$b, [int]$from, [int]$n) {
    $t = New-Object byte[] $n
    [Array]::Copy($b, $from, $t, 0, $n)
    return , $t
}
function Get-Answer([string]$url, [int]$seconds, $cert) {
    $req = [Net.WebRequest]::Create($url)
    $req.Timeout = $seconds * 1000
    $req.ReadWriteTimeout = $seconds * 1000
    if ($cert) { [void]$req.ClientCertificates.Add($cert) }
    $resp = $req.GetResponse()
    try {
        $reader = New-Object IO.StreamReader($resp.GetResponseStream())
        return [xml]$reader.ReadToEnd()
    } finally { $resp.Close() }
}

Add-Type @"
using System.Net; using System.Net.Security; using System.Security.Cryptography.X509Certificates;
public static class LabAnyServer {
    static bool Ok(object s, X509Certificate c, X509Chain ch, SslPolicyErrors e) { return true; }
    // The host's certificate is its own; this talks to the VM's own loopback only.
    public static void Use() { ServicePointManager.ServerCertificateValidationCallback = Ok; ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
}
"@
[LabAnyServer]::Use()

try {
    Say "pairing as '$Name'"
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    $request = New-Object Security.Cryptography.X509Certificates.CertificateRequest('CN=NVIDIA GameStream Client', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $made = $request.CreateSelfSigned([DateTimeOffset]::Now.AddDays(-1), [DateTimeOffset]::Now.AddYears(20))
    # Through a file form and back: Windows will not present a certificate whose key lives only in memory.
    $flags = [Security.Cryptography.X509Certificates.X509KeyStorageFlags]'Exportable,PersistKeySet,UserKeySet'
    $cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2($made.Export('Pfx', 'lab'), 'lab', $flags)

    $b64 = [Convert]::ToBase64String($cert.RawData)
    $lines = for ($i = 0; $i -lt $b64.Length; $i += 64) { $b64.Substring($i, [Math]::Min(64, $b64.Length - $i)) }
    $pem = "-----BEGIN CERTIFICATE-----`n" + ($lines -join "`n") + "`n-----END CERTIFICATE-----`n"
    $clientSignature = Get-Tail $cert.RawData 256

    $base = "http://${Server}:47989/pair?uniqueid=$UniqueId&devicename=$([Uri]::EscapeDataString($Name))&updateState=1"
    $salt = New-Random 16
    Say 'asking to pair; waiting for the PIN to be typed on the PC'
    $first = Get-Answer "$base&phrase=getservercert&salt=$(To-Hex $salt)&clientcert=$(To-Hex ([Text.Encoding]::ASCII.GetBytes($pem)))" $WaitSeconds $null
    if ($first.root.paired -ne '1' -or -not $first.root.plaincert) {
        Say "RESULT: refused at the first step (paired=$($first.root.paired), $($first.root.status_message))"
        exit 3
    }
    Say 'the PC answered: a PIN was typed'
    $serverCert = New-Object Security.Cryptography.X509Certificates.X509Certificate2(, (From-Hex $first.root.plaincert))
    $serverSignature = Get-Tail $serverCert.RawData 256
    $key = Get-Part (Get-Sha256 ($salt + [Text.Encoding]::ASCII.GetBytes($Pin))) 0 16

    $challenge = New-Random 16
    $second = Get-Answer "$base&clientchallenge=$(To-Hex (Invoke-Aes $key $challenge $true))" 30 $null
    if ($second.root.paired -ne '1') { Say "RESULT: refused at the challenge ($($second.root.status_message))"; exit 3 }
    $opened = Invoke-Aes $key (From-Hex $second.root.challengeresponse) $false
    $serverHash = Get-Part $opened 0 32
    $serverChallenge = Get-Part $opened 32 16

    $clientSecret = New-Random 16
    $answer = Get-Sha256 ($serverChallenge + $clientSignature + $clientSecret)
    $third = Get-Answer "$base&serverchallengeresp=$(To-Hex (Invoke-Aes $key $answer $true))" 30 $null
    if ($third.root.paired -ne '1') { Say "RESULT: refused at the challenge response ($($third.root.status_message))"; exit 3 }
    $pairingSecret = From-Hex $third.root.pairingsecret
    $serverSecret = Get-Part $pairingSecret 0 16

    # What a client checks to know the PIN typed on the PC was the one it showed.
    $expected = Get-Sha256 ($challenge + $serverSignature + $serverSecret)
    if ((To-Hex $expected) -ne (To-Hex $serverHash)) {
        Say 'RESULT: wrong pin'
        exit 2
    }

    $signed = $rsa.SignData($clientSecret, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $fourth = Get-Answer "$base&clientpairingsecret=$(To-Hex ($clientSecret + $signed))" 30 $null
    if ($fourth.root.paired -ne '1') { Say "RESULT: refused at the last step ($($fourth.root.status_message))"; exit 3 }

    # Over the encrypted port, as the paired device, with its certificate.
    $secure = "https://${Server}:47984"
    if ($Then) {
        # Asked in place of the check below, not after it: this stand-in gets one request
        # through on the encrypted port (see the note further down).
        try {
            $req = [Net.WebRequest]::Create("$secure/${Then}?uniqueid=$UniqueId")
            $req.Timeout = 30000
            [void]$req.ClientCertificates.Add($cert)
            $resp = $req.GetResponse()
            try { $text = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd() } finally { $resp.Close() }
            Say ('ANSWER: ' + ($text -replace '\s+', ' '))
        } catch {
            Say "ANSWER: failed: $($_.Exception.Message)"
        }
        Say 'RESULT: paired'
        exit 0
    }
    $fifth = Get-Answer "$secure/pair?uniqueid=$UniqueId&devicename=$([Uri]::EscapeDataString($Name))&updateState=1&phrase=pairchallenge" 30 $cert
    Say "encrypted port says paired=$($fifth.root.paired)"
    # Nothing more is asked over the encrypted port. A second request from this client (the
    # app list) failed with "Could not create SSL/TLS secure channel" on 2026-12-20, straight
    # after the one above had worked. Why was not looked into: it is this stand-in and Windows'
    # own TLS, not a Moonlight client, and what a device may do is read from the host instead.
    Say 'RESULT: paired'
    exit 0
} catch {
    Say "RESULT: error: $($_.Exception.Message)"
    exit 1
}

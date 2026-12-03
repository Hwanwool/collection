param(
    [int]$Port = 8080,
    [switch]$NoBrowser
)

# ============================================================
#  MechanismDemo 离线包 · 轻量本地静态 Web 服务器
#
#  说明：
#   Blazor WebAssembly 应用必须经 HTTP 访问（浏览器禁止 file://
#   加载 .wasm/.dll），本脚本在 127.0.0.1 起一个零依赖静态服务
#   器，提供 .wasm / .dll / .js 等正确 MIME 类型，并自动打开浏览器。
#   无需安装任何组件、无需管理员权限；关闭窗口或按 Ctrl+C 即退出。
#
#  用法：
#     powershell -NoProfile -ExecutionPolicy Bypass -File .\start-server.ps1
#     powershell -NoProfile -ExecutionPolicy Bypass -File .\start-server.ps1 -Port 9000 -NoBrowser
# ============================================================

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($root)) { $root = Split-Path -Parent $MyInvocation.MyCommand.Path }

# ---- MIME 类型表（关键项：.wasm 必须为 application/wasm）----
$mime = @{
    '.html'       = 'text/html; charset=utf-8'
    '.htm'        = 'text/html; charset=utf-8'
    '.js'         = 'text/javascript; charset=utf-8'
    '.mjs'        = 'text/javascript; charset=utf-8'
    '.css'        = 'text/css; charset=utf-8'
    '.json'       = 'application/json; charset=utf-8'
    '.map'        = 'application/json'
    '.wasm'       = 'application/wasm'
    '.dll'        = 'application/octet-stream'
    '.dat'        = 'application/octet-stream'
    '.pdb'        = 'application/octet-stream'
    '.ico'        = 'image/x-icon'
    '.png'        = 'image/png'
    '.jpg'        = 'image/jpeg'
    '.jpeg'       = 'image/jpeg'
    '.gif'        = 'image/gif'
    '.svg'        = 'image/svg+xml'
    '.webp'       = 'image/webp'
    '.woff'       = 'font/woff'
    '.woff2'      = 'font/woff2'
    '.ttf'        = 'font/ttf'
    '.eot'        = 'application/vnd.ms-fontobject'
    '.txt'        = 'text/plain; charset=utf-8'
    '.webmanifest' = 'application/manifest+json'
}

# ---- 发送 HTTP 响应（HEAD 只带头）----
function Send-FileResponse {
    param(
        [System.Net.Sockets.NetworkStream]$Stream,
        [int]$StatusCode,
        [string]$StatusText,
        [string]$ContentType,
        [byte[]]$Body,
        [switch]$HeadOnly
    )
    $head = "HTTP/1.1 $StatusCode $StatusText`r`n" +
            "Content-Type: $ContentType`r`n" +
            "Content-Length: $($Body.Length)`r`n" +
            "Cache-Control: no-store`r`n" +
            "Connection: close`r`n`r`n"
    $headBytes = [System.Text.Encoding]::ASCII.GetBytes($head)
    $Stream.Write($headBytes, 0, $headBytes.Length)
    if (-not $HeadOnly -and $Body.Length -gt 0) {
        $Stream.Write($Body, 0, $Body.Length)
    }
    $Stream.Flush()
}

# ---- 处理单个客户端连接 ----
function Handle-Client {
    param([System.Net.Sockets.TcpClient]$Client)
    try {
        $stream = $Client.GetStream()
        $stream.ReadTimeout = 20000

        # 读取请求头（直到 \r\n\r\n，上限 64KB）
        $head = ''
        $buf = New-Object byte[] 4096
        $end = -1
        while ($head.Length -lt 65536) {
            $n = $stream.Read($buf, 0, $buf.Length)
            if ($n -le 0) { break }
            $head += [System.Text.Encoding]::ASCII.GetString($buf, 0, $n)
            $end = $head.IndexOf("`r`n`r`n")
            if ($end -ge 0) { break }
        }
        if ($end -lt 0) { return }

        $requestLine = ($head.Substring(0, $end) -split "`r`n")[0]
        $parts = $requestLine -split ' '
        if ($parts.Count -lt 2) { return }
        $method = $parts[0]
        if ($method -ne 'GET' -and $method -ne 'HEAD') {
            Send-FileResponse -Stream $stream -StatusCode 405 -StatusText 'Method Not Allowed' `
                -ContentType 'text/plain' -Body ([Text.Encoding]::UTF8.GetBytes('Method Not Allowed')) -HeadOnly:($method -eq 'HEAD')
            return
        }

        # 解析路径：去 query / 片段、URL 解码
        $rawPath = $parts[1]
        $q = $rawPath.IndexOfAny([char[]]@('?', '#'))
        if ($q -ge 0) { $rawPath = $rawPath.Substring(0, $q) }
        if ($rawPath -eq '') { $rawPath = '/' }
        $decoded = [System.Uri]::UnescapeDataString($rawPath)

        # 目录穿越防护
        $fsPath = $root + $decoded.Replace('/', [IO.Path]::DirectorySeparatorChar)
        $full = [IO.Path]::GetFullPath($fsPath)
        if (-not $full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Send-FileResponse -Stream $stream -StatusCode 403 -StatusText 'Forbidden' `
                -ContentType 'text/plain' -Body ([Text.Encoding]::UTF8.GetBytes('Forbidden')) -HeadOnly:($method -eq 'HEAD')
            return
        }

        # 目录 -> index.html
        if ([IO.Directory]::Exists($full)) {
            $full = Join-Path $full 'index.html'
        }
        if (-not [IO.File]::Exists($full)) {
            Send-FileResponse -Stream $stream -StatusCode 404 -StatusText 'Not Found' `
                -ContentType 'text/plain' -Body ([Text.Encoding]::UTF8.GetBytes('404 Not Found')) -HeadOnly:($method -eq 'HEAD')
            return
        }

        $ext = [IO.Path]::GetExtension($full).ToLowerInvariant()
        $ct = if ($mime.ContainsKey($ext)) { $mime[$ext] } else { 'application/octet-stream' }
        $body = [IO.File]::ReadAllBytes($full)
        Send-FileResponse -Stream $stream -StatusCode 200 -StatusText 'OK' `
            -ContentType $ct -Body $body -HeadOnly:($method -eq 'HEAD')
    }
    catch {
        # 连接中断等：静默忽略，避免服务器崩溃
    }
    finally {
        try { $Client.Close() } catch { }
    }
}

# ---- 1. 从 $Port 起寻找空闲端口（TcpListener 无需管理员权限）----
$listener = $null
for ($p = $Port; $p -lt $Port + 100; $p++) {
    $try = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $p)
    try {
        $try.Start()
        $listener = $try
        $Port = $p
        break
    }
    catch {
        try { $try.Stop() } catch { }
    }
}
if ($null -eq $listener) {
    Write-Host "[错误] 端口 $Port-$($Port + 99) 均被占用，无法启动服务器。" -ForegroundColor Red
    Read-Host '按回车键退出'
    exit 1
}

$url = "http://127.0.0.1:$Port/"

# ---- 2. 打开默认浏览器 ----
if (-not $NoBrowser) {
    try { Start-Process $url } catch { }
}

# ---- 3. 接受连接并处理（同步循环）----
Write-Host ''
Write-Host '  ====================================================' -ForegroundColor DarkGray
Write-Host '   MechanismDemo · 离线演示已启动' -ForegroundColor Cyan
Write-Host "   浏览器访问:  $url" -ForegroundColor Yellow
Write-Host '   按 Ctrl+C 或关闭本窗口即可退出' -ForegroundColor DarkGray
Write-Host '  ====================================================' -ForegroundColor DarkGray
Write-Host ''

try {
    # 注意：此处必须使用同步 Accept。若改用 BeginAcceptTcpClient + 异步
    # 回调 ScriptBlock，回调需要抢同一个 runspace 才能执行，而主循环
    # 一旦忙于等待，回调将永远排不上队，连接将无人受理。
    # 同步逐个处理对本地单用户演示完全够用（回环传输极快）。
    while ($true) {
        $client = $listener.AcceptTcpClient()
        Handle-Client $client
    }
}
catch {
    # 端口被释放（Ctrl+C / 窗口关闭）时 Accept 会抛出，属正常退出路径
}
finally {
    try { $listener.Stop() } catch { }
}

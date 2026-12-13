# Fills a LINGSERVE_HOME with realistic engine state (docs/PROTOCOL.md) so the control panel can be
# developed and screenshot-tested without the engine. Re-run to refresh the timestamps.
#   mock_state.ps1                      write once
#   mock_state.ps1 -Live                keep daemon.tsv "now" fresh every second (Ctrl+C to stop)
param(
  [string]$SH = "C:\Users\User\AppData\Local\Temp\claude\s\520153236507\scratchpad\mockhome",
  [switch]$Live,
  [switch]$NoEngine
)
$ErrorActionPreference = 'Stop'
$rnd = New-Object System.Random 42
function Epoch { [int64][Math]::Floor(([DateTime]::UtcNow - [DateTime]'1970-01-01').TotalSeconds) }
$now = Epoch
foreach ($d in 'state','logs','cmd') { New-Item -ItemType Directory -Force -Path (Join-Path $SH $d) | Out-Null }
function W([string]$rel, [string[]]$lines) {
  $p = Join-Path $SH $rel
  New-Item -ItemType Directory -Force -Path (Split-Path $p) | Out-Null
  [IO.File]::WriteAllText($p, (($lines -join "`n") + "`n"), (New-Object Text.UTF8Encoding $false))
}
$TAB = "`t"
# id, name, status, pid, port, front, domain, autostart, uptime, restarts, mem, cpu, reqTotal, bin, bout, rpm, err5xx, frozen, locked, sensitive, root, kind, last, loopback
$sites = @(
 @('studio-linglin-art','studio.linglin.art','running',22584,8460,18460,'studio.linglin.art','login',482100,1,212.4,3.2,184220,48220331,2204551882,41,3,1,1,1,'C:\Users\User\Programs\studio.linglin.art','ling','data commit 2 files',1),
 @('chat-ling-lang-org','chat.ling-lang.org','stopped',0,8440,18440,'chat.ling-lang.org','none',0,0,0,0,9120,1220331,40551882,0,0,0,0,1,'C:\Users\User\Programs\chat.ling-lang.org','ling','stopped by user',2),
 @('ling-gov-org','ling-gov.org','running',50648,6701,16701,'ling-gov.org','login',981200,2,148.9,1.1,402113,91220331,1204551882,66,12,1,0,1,'C:\Users\User\Programs\ling-gov.org','ling','mail sent',3),
 @('exchange-ling-gov-org','exchange.ling-gov.org','unhealthy',88121,6710,16710,'exchange.ling-gov.org','login',3400,7,301.7,12.8,88011,9220331,204551882,18,41,1,1,1,'C:\Users\User\Programs\exchange.ling-gov.org','ling','health check failed 2/4',4),
 @('errors-ling-lang-org','errors.ling-lang.org','running',33012,5523,15523,'errors.ling-lang.org','login',2201200,0,96.2,0.4,20340,3220331,41204551,4,0,1,0,0,'C:\Users\User\Programs\errors.ling-lang.org','ling','report received',5),
 @('bank-linglin-art','bank.linglin.art','external',45280,5001,15001,'bank.linglin.art','boot',0,0,0,0,0,0,0,0,0,0,0,1,'C:\Users\User\Programs\bank.linglin.art','python','port 5001 held by pid 45280',6),
 @('ling-lang-org','ling-lang.org','running',0,5511,15511,'ling-lang.org','login',1299000,0,64.0,0.2,880210,201220331,9904551882,121,2,1,1,0,'C:\Users\User\Programs\ling-lang.org','static','served downloads/ling-win.zip',7),
 @('fu-ling-lang-org','fu.ling-lang.org','crashed',0,6688,16688,'fu.ling-lang.org','boot',0,5,0,0,55120,12220331,804551882,0,88,0,0,0,'C:\Users\User\Programs\fu.ling-lang.org','ling','exit 1: no such image fu-build-runner',8),
 @('sannychat','SannyChat','starting',57848,3013,13013,'chat.sannylin.me','login',6,0,40.0,22.0,1204,330331,5204551,0,0,0,0,1,'C:\Users\User\Programs\SannyChat[ling-lang]','ling','waiting for health',9)
)
$rows = foreach ($s in $sites) { ($s[0..22] | ForEach-Object { "$_" }) -join $TAB }
$rows = foreach ($s in $sites) { (($s[0..22] + @("127.77.0.$($s[23])")) | ForEach-Object { "$_" }) -join $TAB }
W 'state\sites.tsv' $rows
$engine = @("pid${TAB}4242","version${TAB}0.9.0-mock","started${TAB}$($now-7200)","now${TAB}$now","vhost_port${TAB}8088","sites${TAB}$($sites.Count)","tz_offset${TAB}32400","autostart${TAB}none")
W 'state\daemon.tsv' $engine
if ($NoEngine) { Remove-Item (Join-Path $SH 'state\daemon.tsv') -Force }
# per-site series
$epMin = [int64][Math]::Floor($now / 60)
$si = 0
foreach ($s in $sites) {
  $id = $s[0]; $base = [double]$s[15]; $up = $s[2]
  $tr = @(); 
  for ($i = 179; $i -ge 0; $i--) {
    $m = $epMin - $i
    $wave = 0.55 + 0.45 * [Math]::Sin($m / 11.0 + $si) + 0.2 * [Math]::Sin($m / 3.0)
    $req = if ($up -in 'stopped','crashed','external') { if ($i -gt 90) { [int]($base*0.4*$wave) } else { 0 } } else { [Math]::Max(0, [int]($base * $wave + $rnd.Next(0, 6))) }
    $bin = $req * (900 + $rnd.Next(0,300)); $bout = $req * (22000 + $rnd.Next(0, 18000))
    $e5 = if ($rnd.Next(0,40) -eq 0 -and $req -gt 0) { $rnd.Next(1,4) } else { 0 }
    $e4 = [int]($req * 0.04); $e3 = [int]($req * 0.08); $e2 = [Math]::Max(0, $req - $e5 - $e4 - $e3)
    $ms = if ($req -gt 0) { 18 + $rnd.Next(0, 80) } else { 0 }
    $tr += (($m, $req, $bin, $bout, $e2, $e3, $e4, $e5, $ms) -join $TAB)
  }
  W "state\traffic_$id.tsv" $tr
  W "state\top_$id.tsv" @(
    "path${TAB}/${TAB}$($rnd.Next(2000,9000))${TAB}$($rnd.Next(1e6,9e6))", "path${TAB}/static/style.css${TAB}$($rnd.Next(1500,6000))${TAB}$($rnd.Next(1e6,4e6))",
    "path${TAB}/api/session${TAB}$($rnd.Next(900,3000))${TAB}$($rnd.Next(2e5,9e5))", "path${TAB}/forum${TAB}$($rnd.Next(400,1800))${TAB}$($rnd.Next(1e6,7e6))",
    "path${TAB}/shop${TAB}$($rnd.Next(100,900))${TAB}$($rnd.Next(1e5,4e6))", "path${TAB}/downloads/ling-win.zip${TAB}$($rnd.Next(10,300))${TAB}$($rnd.Next(1e8,9e8))",
    "ip${TAB}192.168.0.2${TAB}$($rnd.Next(2000,9000))${TAB}$($rnd.Next(1e6,9e6))", "ip${TAB}203.0.113.54${TAB}$($rnd.Next(400,2200))${TAB}$($rnd.Next(1e6,5e6))", "ip${TAB}198.51.100.7${TAB}$($rnd.Next(100,900))${TAB}$($rnd.Next(1e5,2e6))",
    "host${TAB}$($s[6])${TAB}$($rnd.Next(4000,9000))${TAB}$($rnd.Next(1e6,9e6))", "host${TAB}localhost${TAB}$($rnd.Next(10,90))${TAB}$($rnd.Next(1e4,9e5))",
    "ua${TAB}Horizon/1.0 (LingOS)${TAB}$($rnd.Next(1000,5000))${TAB}$($rnd.Next(1e6,9e6))", "ua${TAB}Mozilla/5.0 Firefox/134${TAB}$($rnd.Next(500,2500))${TAB}$($rnd.Next(1e6,5e6))", "ua${TAB}curl/8.5${TAB}$($rnd.Next(10,200))${TAB}$($rnd.Next(1e3,9e4))"
  )
  # timeline: 36 commits over the last 3 days, a stamp at the start
  $tl = @(); $c = 1; $t0 = $now - 3*86400
  $tl += "c0001${TAB}$t0${TAB}stamp${TAB}412${TAB}$($rnd.Next(2e6,9e6))${TAB}app image"
  $names = 'studio.db','users/ling/avatar.png','mail_outbox/0042.txt','chat.db','storage/uploads/a1.wav','countries.db','data/chain_000231.tsv','errors.db','inbox/report-9921.json'
  for ($k = 1; $k -le 36; $k++) {
    $t = $t0 + [int]($k * (3*86400 / 38.0)) + $rnd.Next(0,900)
    $kind = if ($k -eq 17) { 'restore' } elseif ($k -eq 24) { 'heal' } else { 'data' }
    $n = 1 + $rnd.Next(0,3)
    $sum = (($names | Get-Random -Count ([Math]::Min($n+1,4)) -SetSeed ($k+$si)) -join ', ')
    $tl += ("c{0:D4}${TAB}$t${TAB}$kind${TAB}$n${TAB}$($rnd.Next(4000,2400000))${TAB}$sum" -f ($k + 1))
  }
  W "state\timeline_$id.tsv" $tl
  $hasMail = $id -in 'studio-linglin-art','ling-gov-org','exchange-ling-gov-org'
  W "state\mail_$id.tsv" @("outbox${TAB}$(if ($id -eq 'exchange-ling-gov-org') { 6 } else { 0 })","sent_today${TAB}$($rnd.Next(2,40))","last${TAB}[sent] taellinglin@gmail.com -- [Ling Exchange] New sign-in to your account","watcher${TAB}$(if ($hasMail) { if ($up -eq 'unhealthy') { 'stopped' } else { 'running' } } else { 'none' })")
  W "state\info_$id.tsv" @("command${TAB}bin\ling-studio.exe run --interp app.ling --listen 0.0.0.0 --port $($s[4])","cwd${TAB}$($s[20])","port${TAB}$($s[4])","bind${TAB}0.0.0.0","health${TAB}/health","data_paths${TAB}data;storage;*.db;mail_outbox","stamp_epoch${TAB}$($now-2*86400-3600)","stamp_files${TAB}412","drift_files${TAB}$(if ($id -eq 'exchange-ling-gov-org') {3} else {0})","vault_bytes${TAB}$($rnd.Next(2e7,9e8))","mem_limit_mb${TAB}768","restart_policy${TAB}on-failure:5","data_root${TAB}$($s[20])","protocols${TAB}http")
  # console
  $con = @()
  $hh = [DateTime]::Now.AddMinutes(-40)
  $msgs = @('Running on http://0.0.0.0:{0}','GET /api/session 200 12ms','GET /static/style.css 304 1ms','POST /forum/post 302 38ms','db: wal checkpoint 14 pages','mail: queued 0042.txt','WARN slow query 410ms (forum_threads)','GET /shop 200 22ms','session cleanup removed 3')
  for ($k = 0; $k -lt 60; $k++) { $hh = $hh.AddSeconds($rnd.Next(5,50)); $m = $msgs[$rnd.Next(0,$msgs.Count)] -f $s[4]; $con += ('{0} {1}' -f $hh.ToString('HH:mm:ss'), $m) }
  if ($up -eq 'crashed') { $con += ($hh.ToString('HH:mm:ss') + ' ERROR: Error response from daemon: No such image: fu-build-runner:2030.1'); $con += ($hh.ToString('HH:mm:ss') + ' process exited with code 1') }
  if ($up -eq 'unhealthy') { $con += ($hh.ToString('HH:mm:ss') + ' WARN health check failed (2/4): timeout after 5s') }
  if ($up -eq 'stopped') { $con = $con[0..9] }
  W "logs\$id\console.log" $con
  $si++
}
# universal events
$ev = @()
$srcs = 'supervisor','proxy','freeze','mail','config','engine'
$evmsgs = @{ supervisor = @('started (pid 22584)','health check ok','health check failed (2/4)','restarting after crash','stopped by user'); proxy = @('front 127.77.0.1:18460 listening','upstream 8460 refused connection','5xx burst: 3 in 1 min'); freeze = @('data commit c0032 (2 files, 41 KB)','stamp verified: 0 drifted','drift detected: app\controllers\forum.ling','healed 1 file from stamp','restored data to c0017'); mail = @('[sent] 1 message','outbox has 6 files, watcher stopped'); config = @('autostart set to login','port changed 8460 -> 8460'); engine = @('engine started','vhost listening on :8088','state flushed') }
for ($k = 0; $k -lt 160; $k++) {
  $t = $now - (160 - $k) * 85 - $rnd.Next(0, 40)
  $src = $srcs[$rnd.Next(0,$srcs.Count)]
  $site = if ($src -eq 'engine') { '-' } else { $sites[$rnd.Next(0,$sites.Count)][0] }
  $lvl = 'info'; $m = $evmsgs[$src][$rnd.Next(0,$evmsgs[$src].Count)]
  if ($m -match 'failed|refused|drift|burst|stopped') { $lvl = 'warn' }
  if ($m -match 'crash') { $lvl = 'error' }
  $ev += (($t, $lvl, $site, $src, $m) -join $TAB)
}
$ev += ((($now-20), 'error', 'fu-ling-lang-org', 'supervisor', 'exit code 1: No such image: fu-build-runner:2030.1') -join $TAB)
$ev += ((($now-8), 'warn', 'exchange-ling-gov-org', 'supervisor', 'health check failed (2/4): timeout after 5s') -join $TAB)
W 'logs\events.tsv' $ev
"mock state written to $SH ($($sites.Count) sites)"
if ($Live) {
  while ($true) {
    $n = Epoch
    $e2 = $engine -replace '^now\t.*', "now`t$n"
    W 'state\daemon.tsv' $e2
    Start-Sleep -Seconds 1
  }
}

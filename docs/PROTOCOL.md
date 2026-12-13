# LingServe engine <-> control panel protocol

The engine (`bin\lingserved.exe`, source in `engine\`) runs in the background. The control panel
(`ling\`, a Ling GUI) never talks to sites itself. It reads state files and drops command files.
Everything is plain TSV/INI so Ling can parse it with `str_split`.

Home directory `S` = `%LINGSERVE_HOME%` or `%USERPROFILE%\.lingserve`.

## Liveness
`S\state\daemon.tsv`  key<TAB>value lines: `pid`, `version`, `started` (unix s), `now` (unix s, rewritten
every second; the daemon is alive when `now` is within 5 s of the clock), `vhost_port`, `sites`.

## Sites
`S\state\sites.tsv`, one row per site, tab separated, no header:
```
1 id          2 name        3 status     4 pid        5 port       6 front_port
7 domain      8 autostart   9 uptime_s   10 restarts  11 mem_mb    12 cpu_pct
13 req_total  14 bytes_in   15 bytes_out 16 req_per_min 17 err5xx   18 frozen(0/1)
19 locked(0/1) 20 sensitive(0/1) 21 root 22 kind       23 last_event 24 loopback_ip
```
status: `stopped|starting|running|unhealthy|crashed|external|disabled|frozen-dirty`
(`external` = something else already owns the port; LingServe does not touch it).
autostart: `none|login|boot`. kind: `ling|static|python|node|exe|bat`.

## Per-site series (rewritten ~every 2 s)
- `S\state\traffic_<id>.tsv`  one row per minute, oldest first, max 180 rows:
  `epoch_min  req  bytes_in  bytes_out  s2xx  s3xx  s4xx  s5xx  avg_ms`
- `S\state\top_<id>.tsv`  `kind<TAB>key<TAB>count<TAB>bytes` where kind is `path|ip|host|ua|status`, top 10 each.
- `S\state\timeline_<id>.tsv`  newest last: `commit_id  epoch  kind  files_changed  bytes_added  summary`
  kind: `stamp|data|restore|heal`.
- `S\state\mail_<id>.tsv`  `key<TAB>value`: `outbox` (queued files), `sent_today`, `last` (last sent line), `watcher` (running|stopped|none).
- `S\state\info_<id>.tsv` `key<TAB>value`: `command`, `cwd`, `port`, `bind`, `health`, `data_paths`, `stamp_epoch`,
  `stamp_files`, `drift_files`, `vault_bytes`, `mem_limit_mb`, `restart_policy`, `data_root`, `protocols`.

## Logs
- `S\logs\events.tsv`  universal event log, append only: `epoch  level(info|warn|error)  site_id  source  message`
  (`site_id` is `-` for engine-wide events; source is `supervisor|proxy|freeze|mail|config|engine`).
- `S\logs\<id>\console.log`  site stdout+stderr, each line prefixed `HH:mm:ss `. Rotated at 2 MB (`console.log.1`).
- `S\logs\<id>\access.log`  `epoch  method  host  path  status  bytes_out  ms  client_ip`.

## Commands (panel -> engine)
Write one file `S\cmd\<unixms>-<n>.cmd` containing ONE line of TAB separated fields (write to `.tmp` then rename):
`verb  arg1  arg2 ...`

| verb | args | effect |
|---|---|---|
| `add` | folder | detect and register a site folder |
| `remove` | id | unregister (files untouched) |
| `start` `stop` `restart` | id | process control |
| `start_all` `stop_all` | | |
| `set` | id key value | edit site config (`port`, `domain`, `autostart`, `command`, `bind`, `data_paths`, `mem_limit_mb`, `health`, `sensitive`, `restart_policy`) |
| `stamp` | id | record the clean app image (app files only, not data) |
| `verify` | id | compare app files to the stamp |
| `heal` | id | restore drifted app files from the stamp |
| `lock` `unlock` | id | enforce stamp on every start / read-only app files |
| `commit` | id | force a data timeline commit now |
| `restore` | id commit_id | stop site, restore data to that commit, start again |
| `restore_stamp` | id | stop, put app files back to the stamp, start |
| `export` | id path | write a portable `.lingsite` bundle |
| `autostart_install` | login/none | create or remove the Startup entry for the engine |
| `shutdown` | | stop the engine (sites keep running unless `stop_all` first) |

Results are reported as events (`source=config`/`supervisor`/`freeze`).

## Routing
Each site gets a unique loopback address (`127.77.0.N`, column 24) and a metered front port (column 6).
`S\hosts.map` is written by the engine for browsers: `domain<TAB>http://127.77.0.N:front_port`.

## Additions
- `daemon.tsv` also has `tz_offset` (seconds east of UTC), `vhost_bind`, `home`.
- `S\state\drift_<id>.tsv`: `added|modified|missing|unreadable<TAB>relative path` after `verify` (paths hidden for sensitive sites).
- `set <id> frozen 1` pins the current data state; the site's data is put back to that pin on every start (Deepfreeze mode).
  `set <id> frozen 0` ends it. `set <id> locked 1` verifies the app against the stamp on every start and each minute and heals drift.
- Extra `set` keys: `commit_min_s` (minimum seconds between timeline commits, default 10), `max_vault_gb` (timeline switches itself off if the
  data is larger, default 4), `max_file_mb` (files above this are not tracked, default 512), `timeline` (0 disables), `ignore` (globs),
  `companions` (extra commands run inside the site's sandbox, `;` separated), `sandbox_env` (0 inherits the full environment),
  `load_dotenv` (1 passes `.env` into the process), `max_procs`, `env.NAME`.
- Restore never deletes: files that did not exist at the restore point and app files unknown to the stamp go to `S\vault\<id>\quarantine\`.

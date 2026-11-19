# Logging

The gateway's operational log covers startup, routing summary, one line per
served request, failovers, upstream errors and, optionally, every incident. It
can go to any combination of five sinks:

| Sink | Destination | Structured fields |
|---|---|---|
| `console` | stdout / stderr, the `[confluente] …` lines | no |
| `file` | a plain-text file, rotated daily | no |
| `journald` | the systemd journal, native protocol | yes, as `CONFLUENTE_*` journal fields |
| `syslog` | rsyslog, syslog-ng or journald's syslog socket, local or remote, optionally over TLS | yes, as RFC 5424 structured data |
| `json` | one JSON object per line, on stdout or in a file | yes, flattened |

This is separate from the [request ledger](../reference/ledger.md) and
`incidents.jsonl`. Those are data files that the quota tracker replays and that
you query with `jq`. The log is for people and log pipelines, and turning it up
or down never changes what the ledger records.

## Defaults

With no `logging:` block, the gateway picks one sink:

- **Under systemd** (the packaged user unit, or `systemd-run`): `journald`.
  The gateway checks that its stdout or stderr really is the journal stream,
  not just that `JOURNAL_STREAM` is set. A shell in a desktop terminal
  inherits that variable while writing to a pty.
- **Anywhere else**: `console`, the format the gateway has always printed.

Either way the level is `info`, and the [fallback file](#fallback-file) is on.
The startup line `logging to …` names the sinks, and the fallback file,
whenever the log goes somewhere other than the terminal.

To force **file mode**, list only a file sink:

```yaml
logging:
  sinks:
    - type: file            # confluente.log in the ledger directory
```

## Configuration

```yaml
# gateway.yaml
logging:
  level: info                 # default for every sink
  fallback: ""                # default: <ledger_dir>/confluente.log; "off" disables
  retention_days: 30          # rotated text log files kept (file sinks and fallback)
  sinks:
    - type: console
    - type: journald
      level: debug            # per-sink override
    - type: syslog
      target: tls://logs.example.lan:6514
      facility: local3
      ca_file: /etc/pki/rsyslog/ca.pem
      incidents: true
    - type: json
      path: ~/.local/state/confluente/events.jsonl
```

Listing sinks replaces the default, so add `console` explicitly if you also
want the terminal output. Changes need a restart.

### Common keys

| Key | Default | Meaning |
|---|---|---|
| `type` | — | `console`, `file`, `journald`, `syslog` or `json` |
| `level` | `logging.level` | `trace`, `debug`, `info`, `warning`, `error`, `critical`, `none` |
| `incidents` | `false` | Also write one event per incident row (see below) |
| `app_name` | `confluente` | syslog APP-NAME / TAG, journald `SYSLOG_IDENTIFIER` |

### Incidents

Every row written to `incidents.jsonl` can also become a warning event under
the category `Confluente.Incidents`, with the row's fields attached: `kind`,
`provider`, `model`, `status`, `detail`, `request_id`, and so on. Sinks
receive these only with `incidents: true`, because the gateway already writes
a prose line for most incidents and the terminal would show both.

The forwarding does not depend on the top-level `incidents:` setting. A
deployment can set `incidents: false` (no file on disk) and still ship every
incident to syslog.

Incidents include `auth_rejected` and `host_rejected`. Those are the events
to alert on if something on the machine is probing the gateway.

## Fallback file

Every sink falls back to one text file. When an event can't be delivered, it
is written there instead of being lost. That covers:

- the journal socket is missing (a container, or a distribution without systemd);
- the syslog server refuses the connection, times out, fails the TLS
  handshake, or the gateway is still backing off from an earlier failure;
- the in-memory queue overflows (10,000 events);
- events are still queued when the gateway shuts down;
- a write throws, such as a JSON file on a full disk.

The first diverted event from a sink is preceded by a notice naming the sink
and the reason. When the sink delivers again, a second notice gives the count
of events written to the file meanwhile, so a gap in the journal or on the
syslog server can be explained from the file alone:

```
2026-11-19 19:24:27.860 +01:00 WARNING [gateway] syslog rfc5424 tcp://logs:514 unavailable (Connection refused) — writing its events here until it recovers
2026-11-19 19:31:02.114 +01:00 INFO [gateway] syslog rfc5424 tcp://logs:514 recovered; 212 event(s) were written here meanwhile
```

The fallback writes what the failed sink would have written, at that sink's
level, whatever level a `file` sink on the same path has. If several sinks
fail at once, each event is still written only once.

| `logging.fallback` | Effect |
|---|---|
| empty (default) | `confluente.log` in the ledger directory, which the packaged unit can always write |
| a path | that file; relative paths resolve against the config directory |
| `off` | no fallback; undeliverable events are dropped |

If a `file` sink writes to the same path, it is the fallback: one writer per
file, and events it already recorded are not written again. The file is
created only when first needed, so a gateway whose sinks are healthy leaves no
empty file behind.

## file

```yaml
- type: file
  path: ~/.config/confluente/confluente.log   # default: <ledger_dir>/confluente.log
  retention_days: 90                          # default: logging.retention_days
```

```
2026-11-19 18:55:30.509 +01:00 WARNING [gateway] price for 'kimi-k3' is stale/unverified — run: dotnet run -- prices update
2026-11-19 18:55:31.204 +01:00 INFO [request] [bac54aba] auto -> zai/glm-5.3 (anthropic) | cheapest | in=1200 out=80 $0.0004 | 1.2s
```

Each line has the local time with its UTC offset, the level, the source
(`gateway`, `request`, `incident`, or a framework category) and the message.
An exception follows on the next lines. The file rotates at midnight UTC to
`confluente-YYYY-MM-DD.log`, using the same rules as the ledger, and rotated
files older than `retention_days` are deleted (`0` keeps all). Files are
created owner-only (`0600`). The directory's mode is changed only for the
default location, the ledger directory, which the gateway already keeps
owner-only.

## journald

```yaml
- type: journald
  # socket: /run/systemd/journal/socket   # default
```

Each event becomes a journal entry with its real `PRIORITY` (critical 2,
error 3, warning 4, info 6, debug 7) and each field as a journal field:

```sh
journalctl --user -u confluente -p warning              # warnings and worse
journalctl --user -u confluente CONFLUENTE_MODEL=glm-5.3
journalctl --user -u confluente CONFLUENTE_REQUEST_ID=ab12cd34
journalctl --user -u confluente CONFLUENTE_CATEGORY=Confluente.Incidents -o json
```

The fixed fields are `MESSAGE`, `PRIORITY`, `SYSLOG_IDENTIFIER` and
`CONFLUENTE_CATEGORY`, plus `CONFLUENTE_EXCEPTION` when an exception is
attached. The request summary adds `CONFLUENTE_REQUEST_ID`, `_PROVIDER`,
`_MODEL`, `_REASON`, `_INPUT_TOKENS`, `_OUTPUT_TOKENS`, `_COST_USD`,
`_LATENCY_MS`, `_BILLING` and the rest of its ledger values.

## syslog

```yaml
- type: syslog
  target: unix:/dev/log       # default
  format: rfc3164             # default for unix:, rfc5424 for the network
  facility: user              # default
```

| `target` | Transport |
|---|---|
| `unix:/dev/log` | Local datagram socket (rsyslog `imuxsock`, or journald's) |
| `udp://host[:514]` | UDP, one message per datagram (capped at 8 KiB) |
| `tcp://host[:514]` | TCP, octet-counted framing (RFC 6587) |
| `tls://host[:6514]` | TCP with TLS (RFC 5425), octet-counted |

**Formats.** `rfc5424` puts the event fields in a structured-data element
`[confluente@32473 request_id="…" model="…" …]`. The MSGID is `gateway`,
`request`, `incident` or `framework`, so the server can route on it. `rfc3164`
is the classic BSD line; on a local socket it omits the hostname, the way
glibc's `syslog()` does, because that is what `imuxsock` and journald parse.
The 32473 in the SD-ID is the private enterprise number RFC 5612 reserves for
documentation.

**Facilities:** `kern`, `user`, `mail`, `daemon`, `auth`, `syslog`, `lpr`,
`news`, `uucp`, `cron`, `authpriv`, `ftp`, `local0`–`local7`.

**Delivery never blocks a request.** Events go into a bounded in-memory queue
that a background task drains. TCP and TLS reconnect with exponential backoff
from 1 s up to 60 s. Events raised while the server is unreachable, during
backoff, or once the queue is full (10,000) go to the
[fallback file](#fallback-file). At shutdown the queue gets up to two seconds
to drain, so a fatal startup error still reaches the server, and whatever is
left after that goes to the fallback file as well.

### TLS

```yaml
- type: syslog
  target: tls://logs.example.lan:6514
  ca_file: /etc/pki/rsyslog/ca.pem       # trust only this CA (PEM bundle)
  server_name: logs.example.lan          # default: the target host
  cert_file: ~/.secrets/confluente-log.crt   # client certificate (mutual TLS)
  key_file: ~/.secrets/confluente-log.key    # its key; chmod 600
```

- Without `ca_file`, the server certificate is checked against the system
  trust store. With it, the chain must end at one of the CAs in that file and
  the system store is not consulted.
- The server name is always verified. There is deliberately no option to skip
  verification.
- `cert_file` and `key_file` enable mutual TLS for rsyslog's
  `StreamDriverAuthMode="x509/name"`. The gateway warns at startup if
  `key_file` is readable by group or others, the same check it applies to
  provider keys.
- The CA, certificate and key are all loaded at startup. A wrong path or a
  malformed PEM stops the gateway with the file named, rather than failing
  silently on every send.

A matching rsyslog receiver:

```
module(load="imtcp" StreamDriver.Name="gtls" StreamDriver.Mode="1"
       StreamDriver.AuthMode="x509/name" PermittedPeer=["confluente-client"])
global(DefaultNetstreamDriverCAFile="/etc/pki/rsyslog/ca.pem"
       DefaultNetstreamDriverCertFile="/etc/pki/rsyslog/server.crt"
       DefaultNetstreamDriverKeyFile="/etc/pki/rsyslog/server.key")
input(type="imtcp" port="6514")
```

### What leaves the machine

Remote syslog sends the same events the console shows: model and provider
ids, token counts, costs, request ids and upstream error details. It never
sends prompt content, keys or tokens. Every message and string field also
passes through the same `sk-…` scrubbing applied to upstream error bodies,
so a provider that echoes a key in an error cannot leak it through the log.

A `udp://` or `tcp://` target that is not loopback triggers a startup warning,
because those lines travel unencrypted. Use `tls://` for any server reached
over a network you don't control.

## json

```yaml
- type: json
  path: ~/.local/state/confluente/events.jsonl   # empty or "-" = stdout
```

```json
{"ts":"2026-11-19T17:55:30.5098652Z","level":"info","category":"Confluente.Requests","message":"[bac54aba] auto -> zai/glm-5.3 (anthropic) | cheapest | in=1200 out=80 $0.0004 | 1.2s","request_id":"bac54aba","provider":"zai","model":"glm-5.3","reason":"cheapest","input_tokens":1200,"output_tokens":80,"billing":"usage","cost_usd":0.0004,"latency_ms":1210}
```

The fixed keys are `ts` (UTC), `level`, `category` and `message`, then every
field flattened in snake_case, then `exception` when present. Numbers and
booleans keep their JSON types, so a shipper can sum `cost_usd` without a
conversion step. The file is created owner-only (`0600`) and opened for each
line, so a logrotate rename is picked up on the next event with no reopen
signal.

Under the packaged user unit, `ProtectHome=read-only` limits writes to
`~/.config/confluente`. Point `path` there, or add a `ReadWritePaths=` override
for another directory.

## Categories

| Category | Contents |
|---|---|
| `Confluente` | Startup, configuration warnings, failovers, upstream errors |
| `Confluente.Requests` | The one-line summary of each served request |
| `Confluente.Incidents` | One event per incident row (opt-in per sink) |
| `Microsoft.*` | ASP.NET Core; warnings and above only |

Diverted events and the sink notices in the fallback file use the same
categories.

ASP.NET's per-request info lines are always filtered out, whatever the sink
level. They would bury the gateway's own summary.

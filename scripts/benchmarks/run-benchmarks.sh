#!/usr/bin/env bash
# Measures pgNimbus's headline performance numbers and writes them to
# bench-results/ as JSON (for history tracking) + Markdown (for humans).
# Run by .github/workflows/benchmark.yml, which the release pipeline calls (a
# tag push, or a manual test run) and which can also be started by hand. It
# does not run on PRs or on pushes to main. Also runs locally on any Linux box
# with the .NET 11 SDK, Xvfb, and a reachable PostgreSQL.
#
# With a baseline (PGNIMBUS_BENCH_BASELINE_REF, the previous release's tag) it
# measures both versions on this machine and compares them. Which runner a job
# gets moves the absolute numbers more than most code changes do: two v1.5.0
# runs an hour apart gave 197 and 239 ms for the same startup. Only a
# comparison made on one machine, in one job, says what the code did.
#
# Metrics:
#   startup_aot_ms   launch → first rendered frame, NativeAOT Release binary
#   startup_jit_ms   launch → first rendered frame, JIT Release build
#   startup_rss_mb   resident memory at first frame (AOT)
#   binary_size_mb   size of the AOT executable alone
#   publish_size_mb  total size of the shipped files in the AOT publish dir
#                     (exe + native deps like libSkiaSharp/libHarfBuzzSharp),
#                     excluding *.pdb/*.dbg debug symbols — the same exclusion
#                     the zip (build-zip.ps1) and MSIX (build-msix.ps1) apply,
#                     so this tracks what the packages actually hold
#   connect_ms       first physical connection of a cold process: mostly the
#                     JIT compiling Npgsql's connect path, so each round (a new
#                     process) gives one sample
#   roundtrip_ms     SELECT 1 on a warm pooled connection
#   first_batch_ms   large SELECT: call → first streamed RowBatch
#   stream_ms        large SELECT: full drain through the streaming path
#   script_ms        a 200-statement seed script in one transaction
#   batch_apply_ms   safe mode's commit of 1,000 staged edits
#
# UI-thread metrics (the 2026-09 UI-thread audit, docs/dev/design/ui-thread-audit.md),
# all of them smaller-is-better:
#   stage_deletes_ms, copy_tsv_ms, history_append_ms, history_load_ms,
#   editor_statement_ms
#                    Core work that used to grow with the data on the UI thread
#                    (PgNimbus.Benchmarks, in process, no server needed)
#   ui_*             the views themselves over big data: a 5,000-table schema, a
#                    5,000-statement script, 50,000 relations in the palette, a
#                    result as wide as the grid shows, a megabyte of plan text, a
#                    key typed at the end of a 5 MB script (tools/UiBench, headless
#                    Avalonia, no display needed); *_rows / *_chips count the rows
#                    a view realized
#
# Startup numbers come from the app itself (PGNIMBUS_STARTUP_PROBE=1 prints
# launch-to-first-frame and exits — see src/PgNimbus.App/StartupProbe.cs); query
# numbers come from the PgNimbus.Benchmarks console project.
#
# How it samples: startup launches run one by one, current then baseline, RUNS
# times; PgNimbus.Benchmarks and UiBench run as whole processes, current then
# baseline, ROUNDS times (each process reports a median of its own). A metric's
# value is the median of its samples, and its range their min and max. Each side
# runs the benchmark programs of its own tag, and only metrics both sides report
# are compared.
#
# Output, in bench-results/:
#   benchmarks.json   the absolute numbers (github-action-benchmark's
#                     customSmallerIsBetter). Renaming a metric here starts its
#                     gh-pages history over.
#   comparison.json   the same format, each metric as a percentage of the
#                     baseline (100 = unchanged); only with a baseline
#   environment.json  the machine, the versions and the two commits
#   summary.md        all of it as Markdown, also sent to the job summary
#
# Environment:
#   PGNIMBUS_BENCH_CONN   connection string (default: localhost/postgres/postgres)
#   PGNIMBUS_BENCH_RUNS   startup samples per mode and side (default 7)
#   PGNIMBUS_BENCH_ROUNDS processes of each benchmark program per side (default 3)
#   PGNIMBUS_BENCH_ROWS   row count for the streaming benchmarks (default 100000)
#   PGNIMBUS_BENCH_PUBLISH_DIR  an existing linux-x64 NativeAOT publish dir to
#                     measure instead of publishing one here (the release
#                     pipeline reuses build-linux's output this way; must
#                     contain PgNimbus.App and its side-car native libs)
#   PGNIMBUS_BENCH_SKIP_AOT=1   skip the AOT publish + AOT metrics, on both
#                     sides (quick local runs)
#   PGNIMBUS_BENCH_BASELINE_REF  a tag or commit to compare with; it is checked
#                     out in a temporary worktree and built there
#   PGNIMBUS_BENCH_BASELINE_PUBLISH_DIR  the baseline's NativeAOT files, e.g. its
#                     release's unpacked linux-x64 .tar.gz; published from the
#                     baseline's checkout when unset
#   PGNIMBUS_BENCH_BASELINE_NOTE  why the caller has no baseline to give; only
#                     printed in the summary
#
# A baseline that can't be built or run ends the comparison, not the script: the
# absolute numbers still come out, and the summary says what went wrong.

set -euo pipefail
cd "$(dirname "$0")/../.."

CONN="${PGNIMBUS_BENCH_CONN:-Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres}"
RUNS="${PGNIMBUS_BENCH_RUNS:-7}"
ROUNDS="${PGNIMBUS_BENCH_ROUNDS:-3}"
ROWS="${PGNIMBUS_BENCH_ROWS:-100000}"
BASELINE_REF="${PGNIMBUS_BENCH_BASELINE_REF:-}"
BASELINE_NOTE="${PGNIMBUS_BENCH_BASELINE_NOTE:-no baseline was given}"
OUT_DIR="bench-results"

# When a change is called out (see judge). Both must hold: the two sides'
# ranges don't overlap, and the medians differ by more than this many percent.
# 20% for times comes from comparing one version with itself for 20 rounds
# (2026-12, a busy 24-core desktop): with 3 rounds about 0.8 of the 20 program
# times were still marked per run, with 5 rounds next to none, and a 1.5x slowdown
# was marked in about 3 of 4 cases. So 3 rounds are for a quick look, and the
# workflow asks for 5. Memory hardly moves between launches, and sizes and counts
# do not move at all.
TIME_THRESHOLD=20
MEMORY_THRESHOLD=5
SIZE_THRESHOLD=2
COUNT_THRESHOLD=2

if [[ "$(uname -s)" != "Linux" ]]; then
    echo "error: this script measures the linux-x64 build and only runs on Linux" >&2
    exit 1
fi

# Every metric, in benchmarks.json's order: key | name | unit | kind.
METRICS=(
    "startup_aot_ms|Startup, launch to first frame (NativeAOT)|ms|time"
    "startup_rss_mb|Memory at first frame (NativeAOT)|MB|memory"
    "binary_size_mb|Binary size (NativeAOT)|MB|size"
    "publish_size_mb|Publish size (NativeAOT, shipped files)|MB|size"
    "startup_jit_ms|Startup, launch to first frame (JIT)|ms|time"
    "connect_ms|Connect, cold pool|ms|time"
    "roundtrip_ms|Round-trip, SELECT 1 warm|ms|time"
    "first_batch_ms|First row batch of a $ROWS-row SELECT|ms|time"
    "stream_ms|Stream $ROWS rows|ms|time"
    "script_ms|Run a 200-statement seed script|ms|time"
    "batch_apply_ms|Commit 1,000 staged edits|ms|time"
    "stage_deletes_ms|Stage 100,000 deletes (safe mode)|ms|time"
    "copy_tsv_ms|Copy 100,000 rows as TSV|ms|time"
    "history_append_ms|Write the history after a run (200 entries, 5 MB)|ms|time"
    "history_load_ms|Load the history (200 entries, 5 MB)|ms|time"
    "editor_statement_ms|Find the caret's statement in a 5 MB script, per key|ms|time"
    "ui_schema_expand_ms|UI: expand a schema of 5,000 tables|ms|time"
    "ui_schema_expand_rows|UI: tree rows realized for 5,000 tables|rows|count"
    "ui_schema_filter_ms|UI: filter 5,000 tables to one|ms|time"
    "ui_script_sections_ms|UI: 5,000 script sections land|ms|time"
    "ui_script_section_chips|UI: script section chips realized|chips|count"
    "ui_palette_key_ms|UI: palette keystroke over 50,000 relations|ms|time"
    "ui_wide_result_ms|UI: widest result the grid shows|ms|time"
    "ui_edit_context_ms|UI: edit context arriving after the rows|ms|time"
    "ui_large_text_ms|UI: show 1 MB of read-only text|ms|time"
    "ui_editor_key_ms|UI: key typed at the end of a 5 MB script|ms|time"
    "ui_history_record_ms|UI: record a run with a full history|ms|time"
)

mkdir -p "$OUT_DIR"
# A comparison left by an earlier run must not pass for this one's.
rm -f "$OUT_DIR"/{benchmarks,comparison,environment}.json "$OUT_DIR/summary.md"

WORK_DIR="$(mktemp -d)"
XVFB_PID=""
cleanup() {
    [[ -z "$XVFB_PID" ]] || kill "$XVFB_PID" 2>/dev/null || true
    # git knows the baseline's checkout as a worktree, so removing the files
    # alone would leave an entry behind in this repository.
    if [[ -d "$WORK_DIR/baseline" ]]; then
        git worktree remove --force "$WORK_DIR/baseline" >/dev/null 2>&1 || true
    fi
    rm -rf "$WORK_DIR"
}
trap cleanup EXIT

# --- a display for the startup runs (the app needs one to open a window) ----
if [[ -z "${DISPLAY:-}" ]]; then
    if [[ ! -e /tmp/.X99-lock ]]; then
        Xvfb :99 -screen 0 1280x800x24 &
        XVFB_PID=$!
        sleep 1
    fi
    export DISPLAY=:99
fi

# --- the two sides -----------------------------------------------------------
# "current" is this checkout; "baseline" joins it once it has built.
SIDES=(current)
declare -A SOURCE=([current]="$PWD") JIT_BINARY=() PUBLISH_DIR=()

# Runs a build command with its output kept aside, shown only if it fails
# (MSBuild writes its errors to stdout).
quietly() {
    local log="$WORK_DIR/build.log"
    "$@" >"$log" 2>&1 && return 0
    tail -n 40 "$log" >&2
    return 1
}

# Builds a side's app and benchmark programs: build_jit <side> [msbuild args...].
# The app's path is asked of MSBuild, because its target framework directory
# (net10.0, net11.0, …) is the side's own.
build_jit() {
    local side=$1 project target
    shift
    for project in src/PgNimbus.App tests/PgNimbus.Benchmarks tools/UiBench; do
        (cd "${SOURCE[$side]}" && quietly dotnet build "$project" -c Release "$@") || return 1
    done
    target=$(cd "${SOURCE[$side]}" && dotnet msbuild src/PgNimbus.App/PgNimbus.App.csproj \
        -getProperty:TargetPath -p:Configuration=Release) || return 1
    JIT_BINARY[$side]="${target%.dll}"
    [[ -x "${JIT_BINARY[$side]}" ]] || { echo "no app at ${JIT_BINARY[$side]}" >&2; return 1; }
}

# Finds or makes a side's NativeAOT files: prepare_aot <side> <existing dir or ""> [msbuild args...].
prepare_aot() {
    local side=$1 dir=$2
    shift 2
    if [[ -n "$dir" ]]; then
        echo "== Using the prebuilt NativeAOT publish at $dir ($side)"
        [[ -f "$dir/PgNimbus.App" ]] || { echo "no PgNimbus.App in $dir" >&2; return 1; }
        # CI hands the publish over as an artifact; artifact zips drop the exec
        # bit (the producer tars to preserve it), so restore it defensively.
        [[ -x "$dir/PgNimbus.App" ]] || chmod +x "$dir/PgNimbus.App" || return 1
        dir=$(cd "$dir" && pwd) || return 1
    else
        echo "== Publishing (NativeAOT linux-x64, $side) — this is the slow part"
        dir="$WORK_DIR/publish-$side"
        (cd "${SOURCE[$side]}" && quietly dotnet publish src/PgNimbus.App -c Release -r linux-x64 \
            -p:PublishAot=true -o "$dir" "$@") || return 1
    fi
    PUBLISH_DIR[$side]="$dir"
}

# NuGetAudit is off for the baseline: an advisory published after that release
# fails its restore (Directory.Build.props makes them errors), and nothing
# built from it ships.
prepare_baseline() {
    git rev-parse --verify --quiet "$BASELINE_REF^{commit}" >/dev/null ||
        { echo "no such commit: $BASELINE_REF" >&2; return 1; }
    quietly git worktree add --detach "$WORK_DIR/baseline" "$BASELINE_REF" || return 1
    SOURCE[baseline]="$WORK_DIR/baseline"
    build_jit baseline -p:NuGetAudit=false || return 1
    if [[ -n "${PUBLISH_DIR[current]:-}" ]]; then
        prepare_aot baseline "${PGNIMBUS_BENCH_BASELINE_PUBLISH_DIR:-}" -p:NuGetAudit=false || return 1
    fi
}

# A warning: an annotation on the run in GitHub Actions, a line anywhere else.
warn() { # <title> <message>
    if [[ "${GITHUB_ACTIONS:-}" == true ]]; then
        echo "::warning title=$1::$2"
    else
        echo "warning: $1: $2"
    fi
}

# Ends the comparison and carries on with the absolute numbers.
drop_baseline() {
    SIDES=(current)
    BASELINE_NOTE="$1"
    rm -rf "$WORK_DIR/samples/baseline"
    warn "No comparison with $BASELINE_REF" "$1"
}

echo "== Building (JIT Release)"
build_jit current || { echo "error: the build failed" >&2; exit 1; }
if [[ -n "${PGNIMBUS_BENCH_PUBLISH_DIR:-}" || -z "${PGNIMBUS_BENCH_SKIP_AOT:-}" ]]; then
    prepare_aot current "${PGNIMBUS_BENCH_PUBLISH_DIR:-}" || { echo "error: no NativeAOT build" >&2; exit 1; }
fi

if [[ -n "$BASELINE_REF" ]]; then
    echo "== Building the baseline, $BASELINE_REF (JIT Release)"
    if prepare_baseline; then
        SIDES=(current baseline)
    else
        drop_baseline "$BASELINE_REF could not be checked out and built"
    fi
fi

# --- samples -----------------------------------------------------------------
# One file per side and metric, one value per line, as the program printed it.
record() { # <side> <metric> <value>
    mkdir -p "$WORK_DIR/samples/$1"
    echo "$3" >>"$WORK_DIR/samples/$1/$2"
}

# Takes one sample from each side, current first: on_each_side <function> [args...]
# calls the function with the side appended. A failure on the current side ends
# the script; one on the baseline ends the comparison.
on_each_side() {
    local side
    for side in "${SIDES[@]}"; do
        "$@" "$side" && continue
        if [[ "$side" == current ]]; then
            echo "error: a benchmark failed: $*" >&2
            exit 1
        fi
        drop_baseline "a benchmark of $BASELINE_REF failed ($*)"
    done
}

# One launch under the startup probe: launch <aot|jit> <record|discard> <side>.
# Each side and mode has a data directory of its own, so the two versions never
# read each other's files (or, on a developer's machine, the real ones).
launch() {
    local mode=$1 keep=$2 side=$3 binary data line
    if [[ "$mode" == aot ]]; then binary="${PUBLISH_DIR[$side]}/PgNimbus.App"; else binary="${JIT_BINARY[$side]}"; fi
    data="$WORK_DIR/data-$side-$mode"
    mkdir -p "$data"
    line=$(PGNIMBUS_STARTUP_PROBE=1 PGNIMBUS_DATA_DIR="$data" PGNIMBUS_CONN="$CONN" timeout 120 "$binary" 2>/dev/null \
        | grep -o 'PGNIMBUS_STARTUP_PROBE window_ms=[0-9.]* rss_bytes=[0-9]*') || return 1
    echo "-- $mode launch ($side, $keep): ${line#PGNIMBUS_STARTUP_PROBE }"
    [[ "$keep" == record ]] || return 0
    record "$side" "startup_${mode}_ms" "$(sed 's/.*window_ms=\([0-9.]*\).*/\1/' <<<"$line")"
    if [[ "$mode" == aot ]]; then
        record "$side" startup_rss_mb "$(to_mb "$(sed 's/.*rss_bytes=\([0-9]*\).*/\1/' <<<"$line")")"
    fi
}

# One process of a benchmark program: run_program <project> <side>.
run_program() {
    local project=$1 side=$2 out name value
    echo "-- $project ($side)"
    out=$(cd "${SOURCE[$side]}" && PGNIMBUS_BENCH_CONN="$CONN" PGNIMBUS_BENCH_ROWS="$ROWS" \
        dotnet run --project "$project" -c Release --no-build) || return 1
    echo "$out"
    while read -r name value; do
        record "$side" "$name" "$value"
    done < <(sed -n 's/^PGNIMBUS_BENCH \([a-z_]*\)=\([0-9.]*\)$/\1 \2/p' <<<"$out")
    if [[ "$side" == current && "$out" =~ PGNIMBUS_BENCH_SERVER\ ([^$'\n']*) ]]; then
        SERVER_VERSION="${BASH_REMATCH[1]}"
    fi
}

to_mb() { # <bytes>
    awk -v bytes="$1" 'BEGIN { printf "%.1f\n", bytes / 1024 / 1024 }'
}

# Measure what ships, not what publish leaves on disk: the zip, the MSIX and the
# Linux packages all exclude debug symbols (*.pdb — see
# scripts/windows/build-zip.ps1 and scripts/windows/build-msix.ps1; *.dbg, the
# file NativeAOT strips linux-x64 symbols into — see
# scripts/linux/build-packages.sh). Counting them here would make the metric
# miss packaging-size changes entirely, and would make a fresh publish look
# bigger than a baseline unpacked from its release's .tar.gz.
measure_size() { # <side>
    local dir="${PUBLISH_DIR[$1]}"
    record "$1" binary_size_mb "$(to_mb "$(stat -c%s "$dir/PgNimbus.App")")"
    record "$1" publish_size_mb "$(to_mb "$(find "$dir" -type f ! -name '*.pdb' ! -name '*.dbg' -printf '%s\n' \
        | awk '{ s += $1 } END { printf "%.0f", s }')")"
}

SERVER_VERSION="unknown"
if [[ -n "${PUBLISH_DIR[current]:-}" ]]; then
    on_each_side measure_size
fi

# One discarded warm-up launch first: the first-ever launch pays cold page/font
# caches and can be 3x the steady state.
for mode in aot jit; do
    [[ "$mode" == jit || -n "${PUBLISH_DIR[current]:-}" ]] || continue
    echo "== Startup ($mode), $RUNS runs per side: ${SIDES[*]}"
    on_each_side launch "$mode" discard
    for ((run = 0; run < RUNS; run++)); do
        on_each_side launch "$mode" record
    done
done

for ((round = 1; round <= ROUNDS; round++)); do
    echo "== Query engine ($ROWS-row stream), round $round of $ROUNDS"
    on_each_side run_program tests/PgNimbus.Benchmarks
    echo "== UI thread (headless views), round $round of $ROUNDS"
    on_each_side run_program tools/UiBench
done

# --- report ------------------------------------------------------------------
# Prints "<median> <min> <max>" of a metric's samples, or fails if it has none.
# The median keeps the program's own number of decimals, one more when it is
# the mean of two samples.
stats() { # <side> <metric>
    local file="$WORK_DIR/samples/$1/$2"
    [[ -s "$file" ]] || return 1
    sort -n "$file" | awk '
        { a[NR] = $1 }
        END {
            mid = int((NR + 1) / 2)
            dot = index(a[1], ".")
            median = NR % 2 ? a[mid] : sprintf("%.*f", (dot ? length(a[1]) - dot : 0) + 1, (a[mid] + a[mid + 1]) / 2)
            print median, a[1], a[NR]
        }'
}

# Compares two sides: judge <kind> <current median min max> <baseline median min max>
# prints "<percent of baseline> <worse|better|same>", or "none none" when the
# baseline is zero and there is nothing to divide by. A time also has to differ by
# more than two steps of its last printed decimal, or rounding alone could turn
# 0.001 ms into 0.002 and read as twice as slow.
judge() {
    local threshold
    case "$1" in
        time) threshold=$TIME_THRESHOLD ;;
        memory) threshold=$MEMORY_THRESHOLD ;;
        size) threshold=$SIZE_THRESHOLD ;;
        count) threshold=$COUNT_THRESHOLD ;;
    esac
    awk -v kind="$1" -v threshold="$threshold" -v c="$2" -v cmin="$3" -v cmax="$4" -v b="$5" -v bmin="$6" -v bmax="$7" '
        BEGIN {
            if (b + 0 == 0) { print (c + 0 == 0 ? "100.0 same" : "none none"); exit }
            percent = c / b * 100
            verdict = "same"
            dot = index(bmin, ".")
            step = kind == "time" ? 10 ^ -(dot ? length(bmin) - dot : 0) : 0
            if (c - b <= 2.001 * step && b - c <= 2.001 * step) threshold = 1e9
            if (cmin + 0 > bmax + 0 && percent > 100 + threshold) verdict = "worse"
            if (cmax + 0 < bmin + 0 && percent < 100 - threshold) verdict = "better"
            printf "%.1f %s\n", percent, verdict
        }'
}

json_string() { # quotes and escapes a one-line string
    local s=${1//\\/\\\\}
    printf '"%s"' "${s//\"/\\\"}"
}

range() { # <min> <max>
    if [[ "$1" == "$2" ]]; then echo "$1"; else echo "$1–$2"; fi
}

COMPARED=""
[[ ${#SIDES[@]} -eq 2 ]] && COMPARED=1
absolute=() relative=() table=() notable=()
for metric in "${METRICS[@]}"; do
    IFS='|' read -r key name unit kind <<<"$metric"
    if ! current=$(stats current "$key"); then
        [[ -z "${PUBLISH_DIR[current]:-}" && "$name" == *NativeAOT* ]] && continue
        echo "error: nothing reported $key" >&2
        exit 1
    fi
    read -r value min max <<<"$current"
    absolute+=("  { \"name\": $(json_string "$name"), \"unit\": \"$unit\", \"value\": $value }")

    if [[ -z "$COMPARED" ]]; then
        table+=("| $name | $value $unit | $(range "$min" "$max") |")
        continue
    fi
    if ! baseline=$(stats baseline "$key"); then
        table+=("| $name | not measured | $value $unit | | | $(range "$min" "$max") |")
        continue
    fi
    read -r base_value base_min base_max <<<"$baseline"
    read -r percent verdict <<<"$(judge "$kind" "$value" "$min" "$max" "$base_value" "$base_min" "$base_max")"
    if [[ "$percent" == none ]]; then
        change="n/a"
    else
        change=$(awk -v p="$percent" 'BEGIN { d = p - 100; printf "%s%.1f%%", (d > 0 ? "+" : ""), d }')
        relative+=("  { \"name\": $(json_string "$name"), \"unit\": \"% of previous release\", \"value\": $percent, \"extra\": $(json_string "$base_value $unit in $BASELINE_REF, now $value $unit") }")
    fi
    if [[ "$verdict" == worse || "$verdict" == better ]]; then
        change="**$change, $verdict**"
    fi
    if [[ "$verdict" == worse ]]; then
        notable+=("$name: $base_value → $value $unit ($(range "$base_min" "$base_max") in $BASELINE_REF, $(range "$min" "$max") now)")
    fi
    table+=("| $name | $base_value $unit | $value $unit | $change | $(range "$base_min" "$base_max") | $(range "$min" "$max") |")
done

write_json_array() { # <file> <items...>
    local file=$1 item separator=""
    shift
    {
        echo "["
        for item in "$@"; do
            printf '%s%s' "$separator" "$item"
            separator=$',\n'
        done
        printf '\n]\n'
    } >"$file"
}

# github-action-benchmark's "customSmallerIsBetter" format, both of them.
write_json_array "$OUT_DIR/benchmarks.json" "${absolute[@]}"
if [[ -n "$COMPARED" ]]; then
    write_json_array "$OUT_DIR/comparison.json" "${relative[@]}"
fi

COMMIT=$(git rev-parse HEAD 2>/dev/null || echo unknown)
CPU=$(sed -n 's/^model name[[:space:]]*: *//p' /proc/cpuinfo | head -n 1)
CPU="${CPU:-unknown}"
CORES=$(nproc)
RAM_GB=$(awk '/^MemTotal:/ { printf "%.1f", $2 / 1024 / 1024 }' /proc/meminfo)
OS=$(. /etc/os-release && echo "$PRETTY_NAME")
KERNEL=$(uname -r)
SDK=$(dotnet --version)
cat >"$OUT_DIR/environment.json" <<EOF
{
  "cpu": $(json_string "$CPU"),
  "logicalCores": $CORES,
  "ramGb": $RAM_GB,
  "os": $(json_string "$OS"),
  "kernel": $(json_string "$KERNEL"),
  "dotnetSdk": $(json_string "$SDK"),
  "postgres": $(json_string "$SERVER_VERSION"),
  "commit": $(json_string "$COMMIT"),
  "baseline": $([[ -n "$COMPARED" ]] && json_string "$BASELINE_REF" || echo null)
}
EOF

{
    echo "### pgNimbus benchmarks"
    echo
    if [[ -n "$COMPARED" ]]; then
        echo "Compared with **$BASELINE_REF**, measured in turns on this same machine."
        echo
        echo "| Metric | $BASELINE_REF | Current | Change | $BASELINE_REF min–max | Current min–max |"
        echo "| --- | ---: | ---: | ---: | ---: | ---: |"
    else
        echo "No comparison with a previous release: $BASELINE_NOTE."
        echo
        echo "| Metric | Value | Min–max |"
        echo "| --- | ---: | ---: |"
    fi
    printf '%s\n' "${table[@]}"
    echo
    if [[ -n "$COMPARED" ]]; then
        echo "A change is marked worse or better only when the two min–max ranges don't"
        echo "overlap and it is over $TIME_THRESHOLD% for a time, $MEMORY_THRESHOLD% for memory, $SIZE_THRESHOLD% for a size or"
        echo "$COUNT_THRESHOLD% for a count. Anything else can be noise."
        echo
    fi
    echo "Startup is the median of $RUNS launches, measured inside the app from OS process"
    echo "start to the first rendered frame. The rest are medians over $ROUNDS processes of"
    echo "\`PgNimbus.Benchmarks\` against a local PostgreSQL (the stream ran at"
    echo "$(stats current rows_per_sec | cut -d' ' -f1) rows/s) and of \`tools/UiBench\` on Avalonia's headless platform"
    echo "(software rendering). Absolute values depend on the machine."
    echo
    echo "$CPU, $CORES logical cores, $RAM_GB GB RAM · $OS, kernel $KERNEL ·"
    echo ".NET SDK $SDK · PostgreSQL $SERVER_VERSION · commit $COMMIT"
} >"$OUT_DIR/summary.md"

cat "$OUT_DIR/summary.md"
if [[ -n "${GITHUB_STEP_SUMMARY:-}" ]]; then
    cat "$OUT_DIR/summary.md" >>"$GITHUB_STEP_SUMMARY"
fi

# A notable regression is a warning on the run, never a failure: someone reads
# the table and decides.
for regression in "${notable[@]}"; do
    warn "Slower or bigger than $BASELINE_REF" "$regression"
done

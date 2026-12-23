#!/usr/bin/env bash
# Runs a command on Linux and says, once a minute and when it ends, how much
# of the machine's memory is in use, and which process has the most: what a
# job that lost its runner had taken is then in its log (#1129).
#
#     tools/ci/with-memory.sh sable fuzz ...
#
# Its lines go to standard error, starting 'memory:'; the command's exit
# status is its own. SABLE_MEMORY_SECONDS is the time between two lines.
set -u

field() {
  awk -v name="$1:" '$1 == name { print int($2 / 1024) }' /proc/meminfo
}

peak=0
largest=0
every=${SABLE_MEMORY_SECONDS:-60}
total=$(field MemTotal)

# The memory in use is what is neither free nor given back when asked for.
measure() {
  used=$((total - $(field MemAvailable)))
  swapped=$(($(field SwapTotal) - $(field SwapFree)))
  read -r resident name < <(ps -eo rss=,comm= --sort=-rss | head -n 1)
  resident=$((resident / 1024))
  if [ $((used + swapped)) -gt "$peak" ]; then peak=$((used + swapped)); fi
  if [ "$resident" -gt "$largest" ]; then largest=$resident; fi
}

"$@" &
command=$!
trap 'kill -TERM "$command" 2>/dev/null' TERM INT HUP
at=0
while kill -0 "$command" 2>/dev/null; do
  measure
  if [ $((at % every)) -eq 0 ]; then
    echo "memory: $used MB of $total in use, $swapped MB swapped; the largest process: $name, $resident MB" >&2
  fi
  at=$((at + 1))
  sleep 1
done
wait "$command"
status=$?
echo "memory: at most $peak MB of $total in use, swap included; the largest process at most $largest MB" >&2
exit "$status"

#!/usr/bin/env python3
"""Every order in which the threads at a RwLock can take their steps.

    python -I tools/bench/rw-lock-model.py [--fault NAME]

The reader/writer lock of runtime/locks.c, step by step: each atomic
operation, each mutex and each condition is a step of its own, and every
interleaving of a few threads' steps is gone through, with 'slots' made by
any reader that finds another, timed acquires giving up at any time, and
tries. It fails if a state is reached where a thread has not finished and none can go
on (a lost wake-up), or a writer is in with another. Change it with the lock.

All that the lock orders by is SEQ_CST in locks.c, so the steps are in one
order that all threads agree on, which is what is gone through here. The
operations that are RELAXED there are a waiter's own count taken back, under
'inner' (whoever reads it too late only wakes no one that sleeps), and looks
before a sleep, which nothing relies on.

--fault breaks one step, to see that the model finds what it is for; 'all'
(each in turn) must find a hang in each. 'kept-wake' is not a fault of the
lock but of a condition: what macOS does with one made where another was
freed, never destroyed (#1249). It ends as that report's process did, one
reader asleep, 'writers' 0.
"""

import argparse
import sys

# What the threads share, by its place in the state.
FIELDS = [
    "readers", "slot0", "slot1", "slots", "writers", "writer_asleep", "readers_asleep",
    "inner", "exclusive",      # who holds it, -1 for no one
    "readers_go", "writer_goes",  # who waits on it, a frozenset
    "kept",                    # wakes of 'readers_go' that will miss one waiter
    "reading", "writing",      # how many are in
]
AT = {name: index for index, name in enumerate(FIELDS)}
FREE = -1
FAULTS = ["reader-looks-first", "writer-looks-first", "wake-without-inner", "last-reader-looks-first", "slots-not-seen", "kept-wake"]


class Model:
    def __init__(self, fault):
        self.fault = fault
        self.steps = {name[3:]: getattr(self, name) for name in dir(self) if name.startswith("at_")}

    # A step takes the shared state (a list of its own to change), the
    # thread's number, what it remembers (where it counted itself in, and
    # what it looked at), and the kind of acquire it makes. It gives the
    # step after and what is remembered then; None if it cannot be taken yet;
    # a list of those where either may be.

    # -- to read: rw_try_read, sable_rwlock_read(_within), sable_rwlock_try_read
    def at_read(self, s, me, memory, kind):
        if kind == "try-read":
            if s[AT["writers"]] != 0:
                return "end", None
        return "read-count", "slot%d" % (me & 1) if s[AT["slots"]] else "readers"

    def at_read_count(self, s, me, memory, kind):
        others = s[AT[memory]]
        s[AT[memory]] += 1
        return "read-look", (memory, others != 0)

    def at_read_look(self, s, me, memory, kind):
        counted, others = memory
        if s[AT["writers"]] != 0:
            return "read-back-out", counted
        s[AT["reading"]] += 1
        if others and counted == "readers" and not s[AT["slots"]]:
            return [("read-make-slots", counted), ("read-in", counted)]
        return "read-in", counted

    def at_read_make_slots(self, s, me, memory, kind):
        s[AT["slots"]] = 1
        return "read-in", memory

    def at_read_in(self, s, me, memory, kind):
        s[AT["reading"]] -= 1
        return self.reader_gone(memory, "end")

    def at_read_back_out(self, s, me, memory, kind):
        return self.reader_gone(memory, "end" if kind == "try-read" else "await")

    # rw_reader_gone
    def reader_gone(self, counted, then):
        return "gone-look-first" if self.fault == "last-reader-looks-first" else "gone", (counted, then)

    def at_gone_look_first(self, s, me, memory, kind):
        return "gone-after-look", memory + (s[AT["writer_asleep"]],)

    def at_gone_after_look(self, s, me, memory, kind):
        counted, then, asleep = memory
        s[AT[counted]] -= 1
        return ("gone-lock" if asleep else then), then if asleep else None

    def at_gone(self, s, me, memory, kind):
        s[AT[memory[0]]] -= 1
        return "gone-look", memory[1]

    def at_gone_look(self, s, me, memory, kind):
        return ("gone-lock", memory) if s[AT["writer_asleep"]] else (memory, None)

    def at_gone_lock(self, s, me, memory, kind):
        return self.lock(s, me, "inner", "gone-signal", memory)

    def at_gone_signal(self, s, me, memory, kind):
        # 'exclusive' lets one writer in at a time: one waits at most.
        assert len(s[AT["writer_goes"]]) <= 1
        s[AT["writer_goes"]] = frozenset()
        return "gone-unlock", memory

    def at_gone_unlock(self, s, me, memory, kind):
        s[AT["inner"]] = FREE
        return memory, None

    # rw_await_writers
    def at_await(self, s, me, memory, kind):
        # The looks before it sleeps may see the writers gone, or be over.
        after = [("await-lock", None)]
        if s[AT["writers"]] == 0:
            after.append(("read", None))
        return after

    def at_await_lock(self, s, me, memory, kind):
        first = "await-look-early" if self.fault == "reader-looks-first" else "await-count"
        return self.lock(s, me, "inner", first, None)

    def at_await_look_early(self, s, me, memory, kind):
        return "await-count-late", s[AT["writers"]] != 0

    def at_await_count_late(self, s, me, memory, kind):
        s[AT["readers_asleep"]] += 1
        return "await-sleep" if memory else "await-up", None

    def at_await_count(self, s, me, memory, kind):
        s[AT["readers_asleep"]] += 1
        return "await-look", None

    def at_await_look(self, s, me, memory, kind):
        if s[AT["writers"]] == 0:
            return "await-up", None
        after = [("await-sleep", None)]
        if kind == "read-within":
            after.append(("await-give-up", None))
        return after

    def at_await_sleep(self, s, me, memory, kind):
        s[AT["readers_go"]] |= {me}
        s[AT["inner"]] = FREE
        return "await-asleep", None

    def at_await_asleep(self, s, me, memory, kind):
        if me in s[AT["readers_go"]]:
            if kind != "read-within":
                return None
            s[AT["readers_go"]] -= {me}
        return "await-woken", None

    def at_await_woken(self, s, me, memory, kind):
        return self.lock(s, me, "inner", "await-look", None)

    def at_await_up(self, s, me, memory, kind):
        s[AT["readers_asleep"]] -= 1
        return "await-unlock", "read"

    def at_await_give_up(self, s, me, memory, kind):
        s[AT["readers_asleep"]] -= 1
        return "await-unlock", "end"

    def at_await_unlock(self, s, me, memory, kind):
        s[AT["inner"]] = FREE
        return memory, None

    # -- to write: sable_rwlock_write(_within), sable_rwlock_try_write
    def at_write(self, s, me, memory, kind):
        if kind == "try-write" and s[AT["writers"]] != 0:
            return "end", None
        return "write-count", None

    def at_write_count(self, s, me, memory, kind):
        s[AT["writers"]] += 1
        return "write-lock", None

    def at_write_lock(self, s, me, memory, kind):
        if s[AT["exclusive"]] != FREE:
            return ("leave", None) if kind != "write" else None
        s[AT["exclusive"]] = me
        return "write-look", "spin"

    # rw_has_readers: 'readers', then 'slots', then each slot, the last first.
    # Remembered is what the look is for.
    def at_write_look(self, s, me, memory, kind):
        if s[AT["readers"]] != 0:
            return self.has_readers(memory, kind)
        return "write-look-slots", memory

    def at_write_look_slots(self, s, me, memory, kind):
        if self.fault == "slots-not-seen" or not s[AT["slots"]]:
            return self.no_readers(s, memory)
        return "write-look-slot1", memory

    def at_write_look_slot1(self, s, me, memory, kind):
        return self.has_readers(memory, kind) if s[AT["slot1"]] != 0 else ("write-look-slot0", memory)

    def at_write_look_slot0(self, s, me, memory, kind):
        return self.has_readers(memory, kind) if s[AT["slot0"]] != 0 else self.no_readers(s, memory)

    def has_readers(self, memory, kind):
        if memory == "spin":
            if kind == "try-write":
                return "write-done", None
            return [("write-look", "spin"), ("sleep-lock", None)]
        return [("sleep", None)] + ([("sleep-over", "write-done")] if kind == "write-within" else [])

    def no_readers(self, s, memory):
        if memory == "asleep":
            return "sleep-over", "write-in"
        return "write-in", None

    def at_sleep_lock(self, s, me, memory, kind):
        return self.lock(s, me, "inner", "sleep-say", None)

    def at_sleep_say(self, s, me, memory, kind):
        s[AT["writer_asleep"]] = 1
        return "write-look", "asleep"

    def at_sleep(self, s, me, memory, kind):
        s[AT["writer_goes"]] |= {me}
        s[AT["inner"]] = FREE
        return "asleep", None

    def at_asleep(self, s, me, memory, kind):
        if me in s[AT["writer_goes"]]:
            if kind != "write-within":
                return None
            s[AT["writer_goes"]] -= {me}
        return "woken", None

    def at_woken(self, s, me, memory, kind):
        return self.lock(s, me, "inner", "write-look", "asleep")

    def at_sleep_over(self, s, me, memory, kind):
        s[AT["writer_asleep"]] = 0
        return "sleep-unlock", memory

    def at_sleep_unlock(self, s, me, memory, kind):
        s[AT["inner"]] = FREE
        return memory, None

    def at_write_in(self, s, me, memory, kind):
        s[AT["writing"]] += 1
        return "write-out", None

    def at_write_out(self, s, me, memory, kind):
        s[AT["writing"]] -= 1
        return "write-done", None

    def at_write_done(self, s, me, memory, kind):
        s[AT["exclusive"]] = FREE
        return "leave", None

    # rw_writer_gone
    def at_leave(self, s, me, memory, kind):
        if self.fault == "writer-looks-first":
            return "leave-late", s[AT["readers_asleep"]]
        s[AT["writers"]] -= 1
        return ("leave-look" if s[AT["writers"]] == 0 else "end"), None

    def at_leave_late(self, s, me, memory, kind):
        s[AT["writers"]] -= 1
        return ("leave-lock" if s[AT["writers"]] == 0 and memory > 0 else "end"), None

    def at_leave_look(self, s, me, memory, kind):
        if s[AT["readers_asleep"]] == 0:
            return "end", None
        return "leave-wake" if self.fault == "wake-without-inner" else "leave-lock", None

    def at_leave_lock(self, s, me, memory, kind):
        return self.lock(s, me, "inner", "leave-wake", None)

    def at_leave_wake(self, s, me, memory, kind):
        waiting = s[AT["readers_go"]]
        if s[AT["kept"]] and waiting:
            s[AT["readers_go"]] = frozenset({min(waiting)})
        else:
            s[AT["readers_go"]] = frozenset()
        return "end" if self.fault == "wake-without-inner" else "leave-unlock", None

    def at_leave_unlock(self, s, me, memory, kind):
        s[AT["inner"]] = FREE
        return "end", None

    def lock(self, s, me, mutex, then, memory):
        if s[AT[mutex]] != FREE:
            return None
        s[AT[mutex]] = me
        return then, memory


def start_of(kind):
    return "read" if "read" in kind else "write"


def explore(threads, fault):
    """How many states the threads can come to, each a list of the kinds of
    acquire it makes one after another, and the first bad one: what is wrong
    with it and the steps that lead there."""
    model = Model(fault)
    steps = {name.replace("_", "-"): step for name, step in model.steps.items()}
    shared = [0] * len(FIELDS)
    shared[AT["inner"]] = shared[AT["exclusive"]] = FREE
    shared[AT["readers_go"]] = shared[AT["writer_goes"]] = frozenset()
    shared[AT["kept"]] = fault == "kept-wake"
    first = (tuple(shared), tuple((0, start_of(kinds[0]), None) for kinds in threads))
    before = {first: None}
    todo = [first]

    def path(state):
        steps_taken = []
        while before[state] is not None:
            state, step = before[state]
            steps_taken.append(step)
        return steps_taken[::-1]

    while todo:
        state = todo.pop()
        shared, places = state
        moved = False
        for me, (turn, step, memory) in enumerate(places):
            if step == "end":
                continue
            changed = list(shared)
            after = steps[step](changed, me, memory, threads[me][turn])
            if after is None:
                continue
            moved = True
            for then, remembered in after if isinstance(after, list) else [after]:
                at = turn
                if then == "end":
                    remembered = None
                    if turn + 1 < len(threads[me]):
                        at, then = turn + 1, start_of(threads[me][turn + 1])
                next_state = (tuple(changed), places[:me] + ((at, then, remembered),) + places[me + 1:])
                if next_state not in before:
                    before[next_state] = (state, "%d %s: %s" % (me, threads[me][turn], step))
                    todo.append(next_state)

        if shared[AT["writing"]] > 1 or (shared[AT["writing"]] and shared[AT["reading"]]):
            return len(before), ("a writer is in with another", state, path(state))
        if not moved and any(step != "end" for _, step, _ in places):
            return len(before), ("a thread sleeps with nothing left to wake it", state, path(state))

    return len(before), None


READ, WRITE = "read", "write"
CASES = [
    # Two of each, and one of each twice over.
    [[READ], [READ], [WRITE], [WRITE]],
    [[READ, READ], [READ, READ], [WRITE, WRITE]],
    [[READ, READ], [WRITE], [WRITE, WRITE]],
    [[READ, WRITE], [WRITE, READ], [READ, WRITE]],
    # Three readers, so that one makes the slots while others are counted without.
    [[READ, READ], [READ], [READ], [WRITE]],
    # Those that give up, or only try, beside those that wait.
    [[READ], ["read-within"], [WRITE], ["write-within"]],
    [[READ, READ], ["write-within", "write-within"], [WRITE]],
    [["read-within", READ], [READ], ["write-within"], ["try-write"]],
    [[READ], ["try-read", "try-read"], [WRITE], ["try-write"]],
]


def describe(threads):
    return " | ".join(", ".join(kinds) for kinds in threads)


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("--fault", choices=FAULTS + ["all"], help="break one step; 'all': each must be found")
    fault = arguments.parse_args().fault
    if fault == "all":
        missed = 0
        for each in FAULTS:
            found = next((bad for bad in (explore(threads, each)[1] for threads in CASES) if bad), None)
            print("%-24s %s" % (each, "found: " + found[0] if found else "NOT FOUND"))
            missed += found is None
        return 1 if missed else 0

    for threads in CASES:
        states, bad = explore(threads, fault)
        print("%9d states  %s" % (states, describe(threads)))
        if bad:
            what, (shared, places), steps = bad
            print("\n%s, after %d steps:" % (what, len(steps)))
            print("\n".join("  " + step for step in steps))
            print("then: " + ", ".join("%s %s" % (name, sorted(value) if isinstance(value, frozenset) else value)
                                       for name, value in zip(FIELDS, shared)))
            print("threads at: " + ", ".join(step for _, step, _ in places))
            return 1
    print("every order ends with every thread done")
    return 0


if __name__ == "__main__":
    sys.exit(main())

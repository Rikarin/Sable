// The page's calls (docs/05 §5.2.16, docs/06 "Calling JavaScript"): what a
// program built for the browser waits for that only the page can give.
//
// A call of the page's, made by the standard library (Sable.Core's
// JavaScript), is opened here with the wait list its task parks in, and its
// handle given to the page. The page settles it once (sable_page_settle),
// with text or an error's message written where sable_page_room says, which
// wakes the task; the library reads what it was given and closes it. While
// any is open, the executor goes back to the page when no task can run
// (tasks.c's 'page_waits' and 'main_away'), and the page calls sable_run
// once it has settled one, or when sable_next_wake says the earliest
// sleeper is due. One thread: nothing here is locked.
//
// The page's side is runtime/browser/sable.mjs. Only a browser's runtime
// has this file (SABLE_BROWSER); its functions are the module's exports.

#define SABLE_PAGE_EXPORT(name) __attribute__((export_name(name), used))

enum { PAGE_FREE, PAGE_WAITING, PAGE_RESOLVED, PAGE_REJECTED };

typedef struct PageCall {
    int32_t handle; // the page's name for it; 0 when the entry is free
    int32_t state;
    void *woken;    // the wait list its task parks in
    char *text;     // what it was settled with, and how many bytes
    int32_t count;
} PageCall;

static struct {
    PageCall *calls;
    int64_t count, capacity;
    int32_t last; // the latest handle given: none is given twice
} page;

static PageCall *page_call(int32_t handle) {
    for (int64_t i = 0; handle > 0 && i < page.count; i++) {
        if (page.calls[i].handle == handle) {
            return &page.calls[i];
        }
    }

    return NULL;
}

// A free entry: the table grown when none is.
static PageCall *page_call_free(void) {
    for (int64_t i = 0; i < page.count; i++) {
        if (page.calls[i].handle == 0) {
            return &page.calls[i];
        }
    }

    if (page.count == page.capacity) {
        int64_t capacity = page.capacity < 8 ? 8 : page.capacity * 2;
        PageCall *grown = realloc(page.calls, (size_t)capacity * sizeof *grown);
        if (grown == NULL) {
            sable_trap("out of memory");
        }

        page.calls = grown;
        page.capacity = capacity;
    }

    PageCall *call = &page.calls[page.count++];
    memset(call, 0, sizeof *call);
    return call;
}

// A call opened, whose task parks in 'woken' (a WaitList's): its handle.
int32_t sable_page_open(int64_t woken) {
    PageCall *call = page_call_free();
    if (page.last == INT32_MAX) {
        page.last = 0;
    }

    call->handle = ++page.last;
    call->state = PAGE_WAITING;
    call->woken = (void *)(intptr_t)woken;
    call->text = NULL;
    call->count = 0;
    page_waits++;
    return call->handle;
}

// Whether it waits (1), was resolved (2) or rejected (3); 0 for a handle
// that is not open.
int32_t sable_page_state(int32_t handle) {
    PageCall *call = page_call(handle);
    return call == NULL ? PAGE_FREE : call->state;
}

// What it was settled with: the bytes, and how many.
char *sable_page_text(int32_t handle) {
    PageCall *call = page_call(handle);
    return call == NULL ? NULL : call->text;
}

int32_t sable_page_count(int32_t handle) {
    PageCall *call = page_call(handle);
    return call == NULL ? 0 : call->count;
}

// Done with: its text given back, and the entry free. One still waiting is
// no longer waited for, and the page's settling of it later is refused.
void sable_page_close(int32_t handle) {
    PageCall *call = page_call(handle);
    if (call == NULL) {
        return;
    }

    if (call->state == PAGE_WAITING) {
        page_waits--;
    }

    free(call->text);
    memset(call, 0, sizeof *call);
}

// Room for the 'count' bytes of text the page settles the call with, which
// it writes there before it settles it: NULL for a handle that does not
// wait, and nothing else. With no memory for them the program stops, as it
// does for any allocation that fails; so for more than an int32_t counts,
// which the page's number is then below 0 for.
SABLE_PAGE_EXPORT("sable_page_room") char *sable_page_room(int32_t handle, int32_t count) {
    PageCall *call = page_call(handle);
    if (call == NULL || call->state != PAGE_WAITING) {
        return NULL;
    }

    char *room = count < 0 ? NULL : realloc(call->text, count > 0 ? (size_t)count : 1);
    if (room == NULL) {
        sable_trap("out of memory");
    }

    call->text = room;
    call->count = count;
    return room;
}

// Settles the call, with the text written where sable_page_room said, as
// its value or, 'rejected', its error's message; its task is woken, and
// runs at the page's next sable_run. 0, or -1 for a handle that does not
// wait.
SABLE_PAGE_EXPORT("sable_page_settle") int32_t sable_page_settle(int32_t handle, int32_t rejected) {
    PageCall *call = page_call(handle);
    if (call == NULL || call->state != PAGE_WAITING) {
        return -1;
    }

    call->state = rejected ? PAGE_REJECTED : PAGE_RESOLVED;
    page_waits--;
    sable_waitlist_wake(call->woken);
    return 0;
}

// Runs what can run: the async entry on from where it waited (tasks.c's
// main_go), or, once it has returned, the tasks it left. 1 while there is
// more to come, a call of the page's to be settled or a sleeper due; 0
// when nothing will happen unless the page calls an export.
SABLE_PAGE_EXPORT("sable_run") int32_t sable_run(void) {
    if (main_frame != NULL) {
        main_go(true);
    } else {
        sable_tasks_drain();
    }

    return main_away ? 1 : 0;
}

// Whether the async entry still waits for the page; and, once it has
// finished, its status.
SABLE_PAGE_EXPORT("sable_main_waiting") int32_t sable_main_waiting(void) {
    return main_frame != NULL;
}

SABLE_PAGE_EXPORT("sable_main_status") int32_t sable_main_status(void) {
    return (int32_t)main_status;
}

// In how many milliseconds the earliest sleeper is due, for the page to
// call sable_run then; -1 with none asleep.
SABLE_PAGE_EXPORT("sable_next_wake") double sable_next_wake(void) {
    int64_t earliest = __atomic_load_n(&timers.earliest, __ATOMIC_SEQ_CST);
    if (earliest == INT64_MAX) {
        return -1;
    }

    int64_t left = earliest - sable_time_monotonic();
    return left <= 0 ? 0 : (double)left / 1e6;
}

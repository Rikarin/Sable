// The Sable runtime: what is to be undone at a terminal however the program
// ends, in the order it is. What a program asks for (Sable.IO's
// Console.restoreAtEnd) is data, bytes to write and a mode to put back, as
// what undoes it may run in a signal's handler, or on the thread a crash was
// on: it is kept here, in a place of its own, where such a handler reads it
// without a lock. Part of platform_terminal_posix.c and
// platform_terminal_win32.c, which include it and say how a note is undone.

enum { TERMINAL_NOTES = 8, TERMINAL_NOTE_BYTES = 512 };

// The bytes to write as the program ends, and as it goes on after a stop.
typedef struct TerminalTexts {
    size_t length[2];
    char bytes[2][TERMINAL_NOTE_BYTES];
} TerminalTexts;

typedef struct TerminalNote {
    // When it was made, among everything here to undo; 0 for a free place.
    // Set last, and exchanged for 0 by whoever undoes it, so it is undone
    // once.
    int64_t order;
    // The texts read, and the other, which the next are written to.
    int texts_now;
    TerminalTexts texts[2];
    TerminalPlace place;
} TerminalNote;

static TerminalNote terminal_notes[TERMINAL_NOTES];

// The last order given, and those of what Console did: standard input's
// mode, the alternate screen and the hidden cursor.
static int64_t terminal_last_order;
static int64_t terminal_mode_order, terminal_screen_order, terminal_cursor_order;

// How many are undoing, or doing again, what is here now. A note is written
// to only while none is: so what one reads is not changed under it, as the
// texts it finds would have to be written twice over.
static int terminal_readers;

static int64_t terminal_next_order(void) {
    return __atomic_add_fetch(&terminal_last_order, 1, __ATOMIC_SEQ_CST);
}

static void terminal_no_readers(void) {
    while (__atomic_load_n(&terminal_readers, __ATOMIC_SEQ_CST) != 0) {
        sable_time_sleep(1000000);
    }
}

static const TerminalTexts *terminal_texts(const TerminalNote *note) {
    return &note->texts[__atomic_load_n(&note->texts_now, __ATOMIC_SEQ_CST)];
}

// What is next of what there is to undo: the latest before the order, or, to
// do it again, the earliest after it. A note's place, or one of Console's;
// -1 for no more.
enum { TERMINAL_IS_MODE = TERMINAL_NOTES, TERMINAL_IS_SCREEN, TERMINAL_IS_CURSOR, TERMINAL_KINDS };

static int terminal_step(int64_t *order, bool back) {
    int found = -1;
    int64_t best = 0;
    int shown = (int)__atomic_load_n(&terminal_shown, __ATOMIC_SEQ_CST);
    for (int i = 0; i < TERMINAL_KINDS; i++) {
        int64_t one = 0;
        if (i < TERMINAL_NOTES) {
            one = __atomic_load_n(&terminal_notes[i].order, __ATOMIC_SEQ_CST);
        } else if (i == TERMINAL_IS_MODE) {
            one = __atomic_load_n(&terminal_mode_now, __ATOMIC_SEQ_CST) != 0 ? __atomic_load_n(&terminal_mode_order, __ATOMIC_SEQ_CST) : 0;
        } else if (i == TERMINAL_IS_SCREEN) {
            one = shown & TERMINAL_ALTERNATE ? __atomic_load_n(&terminal_screen_order, __ATOMIC_SEQ_CST) : 0;
        } else {
            one = shown & TERMINAL_NO_CURSOR ? __atomic_load_n(&terminal_cursor_order, __ATOMIC_SEQ_CST) : 0;
        }

        if (one != 0 && (back ? one < *order && one > best : one > *order && (best == 0 || one < best))) {
            best = one;
            found = i;
        }
    }

    *order = best;
    return found;
}

// Whether there is a note, for the signals to be watched for.
__attribute__((unused)) static bool terminal_noted(void) {
    for (int i = 0; i < TERMINAL_NOTES; i++) {
        if (__atomic_load_n(&terminal_notes[i].order, __ATOMIC_SEQ_CST) != 0) {
            return true;
        }
    }

    return false;
}

// What standard output's terminal is about to show, its order noted first.
static void terminal_order_shown(int shown) {
    int before = (int)__atomic_load_n(&terminal_shown, __ATOMIC_SEQ_CST);
    if (shown & ~before & TERMINAL_ALTERNATE) {
        __atomic_store_n(&terminal_screen_order, terminal_next_order(), __ATOMIC_SEQ_CST);
    }

    if (shown & ~before & TERMINAL_NO_CURSOR) {
        __atomic_store_n(&terminal_cursor_order, terminal_next_order(), __ATOMIC_SEQ_CST);
    }
}

// The note of the order; NULL once it has been undone.
static TerminalNote *terminal_note_of(int64_t order) {
    for (int i = 0; i < TERMINAL_NOTES; i++) {
        if (order != 0 && __atomic_load_n(&terminal_notes[i].order, __ATOMIC_SEQ_CST) == order) {
            return &terminal_notes[i];
        }
    }

    return NULL;
}

static int64_t terminal_note_open(int64_t input, int64_t output) {
    terminal_own();
    for (int i = 0; i < TERMINAL_NOTES; i++) {
        TerminalNote *note = &terminal_notes[i];
        if (__atomic_load_n(&note->order, __ATOMIC_SEQ_CST) == 0) {
            // Whoever freed it may be undoing it still.
            terminal_no_readers();
            if (!terminal_place_open(&note->place, input, output)) {
                return TERMINAL_NOTE_NONE;
            }

            note->texts[0].length[0] = note->texts[0].length[1] = 0;
            __atomic_store_n(&note->texts_now, 0, __ATOMIC_SEQ_CST);
            int64_t order = terminal_next_order();
            __atomic_store_n(&note->order, order, __ATOMIC_SEQ_CST);
            terminal_watch();
            return order;
        }
    }

    return TERMINAL_NOTE_FULL;
}

static bool terminal_note_write(int64_t order, const char *ending, size_t ending_length, const char *resuming, size_t resuming_length) {
    if (ending_length > TERMINAL_NOTE_BYTES || resuming_length > TERMINAL_NOTE_BYTES) {
        return false;
    }

    terminal_no_readers();
    TerminalNote *note = terminal_note_of(order);
    if (note != NULL) {
        int other = !note->texts_now;
        TerminalTexts *texts = &note->texts[other];
        memcpy(texts->bytes[0], ending, ending_length);
        memcpy(texts->bytes[1], resuming, resuming_length);
        texts->length[0] = ending_length;
        texts->length[1] = resuming_length;
        __atomic_store_n(&note->texts_now, other, __ATOMIC_SEQ_CST);
    }

    return true;
}

static bool terminal_note_is(int64_t order) {
    return terminal_note_of(order) != NULL;
}

// How many milliseconds the next note waits once it is taken before it is
// undone, for a test of who waits for whom.
static int64_t terminal_delay;

void sable_terminal_delay_undo_for_tests(int64_t milliseconds) {
    __atomic_store_n(&terminal_delay, milliseconds, __ATOMIC_SEQ_CST);
}

// The note taken by whoever comes to undo it first, and undone.
static void terminal_note_undo(TerminalNote *note, int64_t order) {
    if (__atomic_compare_exchange_n(&note->order, &order, 0, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
        for (int64_t left = __atomic_exchange_n(&terminal_delay, 0, __ATOMIC_SEQ_CST); left > 0; left--) {
            sable_time_sleep(1000000);
        }

        const TerminalTexts *texts = terminal_texts(note);
        terminal_place_undo(&note->place, texts->bytes[0], texts->length[0]);
        terminal_place_close(&note->place);
    }
}

static void terminal_note_close(int64_t order) {
    TerminalHeld held = terminal_hold();
    __atomic_add_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    TerminalNote *note = terminal_note_of(order);
    if (note != NULL) {
        terminal_note_undo(note, order);
    }

    __atomic_sub_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    terminal_release(held);
}

// The platform's: the lines of status erased that what is shown has.
static void terminal_erase_status(int shown);

// All of it, as the program ends, the last done first. What another thread
// has taken to undo is undone as this returns, as the program ends then. That
// is waited for a second at most: a crash in the midst of undoing comes here
// on the thread that was at it.
static void terminal_undo_all(void) {
    TerminalHeld held = terminal_hold();
    __atomic_add_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    int64_t order = INT64_MAX;
    for (int i; (i = terminal_step(&order, true)) >= 0;) {
        if (i < TERMINAL_NOTES) {
            terminal_note_undo(&terminal_notes[i], order);
        } else if (i == TERMINAL_IS_MODE) {
            if (__atomic_exchange_n(&terminal_mode_now, 0, __ATOMIC_SEQ_CST) != 0) {
                terminal_mode_undo();
            }
        } else {
            int bit = i == TERMINAL_IS_SCREEN ? TERMINAL_ALTERNATE : TERMINAL_NO_CURSOR;
            if (__atomic_fetch_and(&terminal_shown, ~bit, __ATOMIC_SEQ_CST) & bit) {
                terminal_write(bit == TERMINAL_ALTERNATE ? "\x1b[?1049l" : "\x1b[?25h");
            }
        }
    }

    terminal_erase_status((int)__atomic_exchange_n(&terminal_shown, 0, __ATOMIC_SEQ_CST));
    __atomic_sub_fetch(&terminal_readers, 1, __ATOMIC_SEQ_CST);
    for (int i = 0; i < 1000 && __atomic_load_n(&terminal_readers, __ATOMIC_SEQ_CST) != 0; i++) {
        sable_time_sleep(1000000);
    }

    terminal_release(held);
}

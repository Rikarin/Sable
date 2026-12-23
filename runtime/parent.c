// The Sable runtime: a program that ends with the one that started it. Part
// of sable_runtime.c, which includes every part in order (see there).

// What 'sable test' and 'sable bench' start a harness with, and 'sable run'
// its program: SABLE_ENDS_WITH, the identifier of the process it is to end
// with, and a '+' after it where all it has started is to end too. A process
// that is killed can tell no one, and no system ends what it started: a
// harness whose 'sable test' had been killed went on for hours (#1691). So
// the program looks itself, on a thread of its own, which goes on whatever
// the program does, and is then killed as the other was. The variable is this
// program's alone: what it starts is not given it.

static int64_t parent_awaited;
static bool parent_with_tree;

static void parent_main(void *argument) {
    (void)argument;
    parent_wait(parent_awaited);
    terminal_restore();
    process_end_killed(parent_with_tree);
}

static void parent_start(void) {
    char *setting = environment_variable("SABLE_ENDS_WITH");
    if (setting == NULL) {
        return;
    }

    char *end;
    parent_awaited = strtoll(setting, &end, 10);
    parent_with_tree = *end == '+';
    free(setting);
    set_environment_variable("SABLE_ENDS_WITH", NULL);
    if (parent_awaited > 1 && parent_watch(parent_awaited, parent_with_tree)) {
        thread_start_sized(parent_main, NULL, 0);
    }
}

// The entry of an Android app made of a Sable library (tools/android/apk.sh,
// docs/05 §5.2.13): android.app.NativeActivity loads lib<name>.so and calls
// ANativeActivity_onCreate, which runs the program's exported
// sable_app_main on a thread of its own — the activity's thread must return
// to Android's looper — with what it prints to logcat, under the tag
// "sable", and finishes the activity when it returns. Its status is then
// said under the tag "sable.exit", after all it printed. The library's
// globals are set up as it loads (a static library's constructor), so the
// runtime is started before this runs.
//
// A prototype, until the compiler builds apps itself: it has no lifecycle
// beyond start and finish.

#include <android/log.h>
#include <android/native_activity.h>
#include <fcntl.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <unistd.h>

extern int sable_app_main(void);

static ANativeActivity *the_activity;
static pthread_t forwarder;
static int forwarding;

// Each line of the program's output and errors, to logcat.
static void *forward(void *argument) {
    FILE *in = fdopen((int)(intptr_t)argument, "r");
    char line[1024];
    while (in != NULL && fgets(line, sizeof line, in) != NULL) {
        __android_log_write(ANDROID_LOG_INFO, "sable", line);
    }

    if (in != NULL) {
        fclose(in);
    }

    return NULL;
}

static void *run(void *argument) {
    (void)argument;
    int status = sable_app_main();
    fflush(stdout);
    fflush(stderr);
    if (forwarding) {
        // The pipe's last writing ends are closed, so that the forwarder
        // comes to its end, with all that was printed in the log.
        int null = open("/dev/null", O_WRONLY);
        dup2(null, STDOUT_FILENO);
        dup2(null, STDERR_FILENO);
        pthread_join(forwarder, NULL);
    }

    __android_log_print(ANDROID_LOG_INFO, "sable.exit", "%d", status);
    ANativeActivity_finish(the_activity);
    return NULL;
}

__attribute__((visibility("default"))) void ANativeActivity_onCreate(ANativeActivity *activity, void *state, size_t size) {
    (void)state;
    (void)size;
    the_activity = activity;
    int ends[2];
    pthread_t thread;
    if (pipe2(ends, O_CLOEXEC) == 0) {
        if (pthread_create(&forwarder, NULL, forward, (void *)(intptr_t)ends[0]) == 0) {
            forwarding = 1;
            dup2(ends[1], STDOUT_FILENO);
            dup2(ends[1], STDERR_FILENO);
            setvbuf(stdout, NULL, _IOLBF, 0);
        } else {
            close(ends[0]);
        }

        close(ends[1]);
    }

    pthread_create(&thread, NULL, run, NULL);
    pthread_detach(thread);
}

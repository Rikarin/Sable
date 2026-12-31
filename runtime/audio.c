// The Sable runtime: the system's default audio output and input, what
// Sable.Audio's AudioOutput plays to and AudioInput records from. Part of
// sable_runtime.c, which includes every part in order (see there).
//
// Frames of 32-bit floats, interleaved, go through a ring between the
// program and the device's side: a thread of the backend's own (WASAPI,
// ALSA) or the system's (Audio Queue Services) that neither allocates nor
// locks. Playing, the program writes and the device side reads, handing the
// device silence when the ring runs dry; recording, the device side writes,
// dropping what finds the ring full, and the program reads. One thread
// writes, one reads; each moves only its own count, so the ring needs no
// lock.
//
// The system's libraries are loaded as the program runs, so a program that
// never opens a stream links none of them: ole32 on Windows, AudioToolbox
// on macOS and iOS, libasound on Linux. WASI and Android have none: open
// reports unsupported.
//
// sable_audio_output_open and sable_audio_input_open give a stream's
// address, or -1 for unsupported, -2 for no device and -3 for a device that
// would not open, the system's status then kept for sable_audio_last_status.

#if defined(_WIN32)
#define COBJMACROS
#include <mmdeviceapi.h>
#include <audioclient.h>
// What the COM headers define that the parts after this one might name.
#undef interface
#undef small
#undef hyper
#elif defined(__APPLE__)
#include <dlfcn.h>
#elif defined(__linux__) && !defined(__ANDROID__)
#include <dlfcn.h>
#include <errno.h>
#endif

enum {
    AUDIO_UNSUPPORTED = -1,
    AUDIO_NO_DEVICE = -2,
    AUDIO_FAILED = -3,
};

enum {
    AUDIO_OPENING = 0,
    AUDIO_RUNNING = 1,
    AUDIO_STOPPING = 2,
    AUDIO_STOPPED = 3,
};

// How many buffers macOS's queue goes through.
enum { AUDIO_QUEUE_BUFFERS = 3 };

typedef struct AudioStream AudioStream;

// The system's status at the calling thread's last failure to open.
static _Thread_local int64_t audio_status;

#if defined(_WIN32) || defined(__APPLE__) || (defined(__linux__) && !defined(__ANDROID__))
#define SABLE_AUDIO 1
#else
#define SABLE_AUDIO 0
#endif

#if SABLE_AUDIO

struct AudioStream {
    float *ring;
    int64_t capacity;
    int channels;
    int rate;

    // Recording rather than playing.
    bool capture;

    // Frames written and frames read, ever: written - read are queued.
    uint64_t written;
    uint64_t read;

    // Playing, frames read that have been played too, as far as the system
    // says. On Windows and Linux, which say how many frames handed to them
    // are still to be played, silence among them: how many were ever, and how
    // many up to the last that came from the ring, the device side's own.
    uint64_t heard;
    uint64_t handed;
    uint64_t sounding;

    // Recording, frames the device gave that found the ring full.
    uint64_t dropped;

    // AUDIO_OPENING to AUDIO_STOPPED; and, failing to open, why.
    int state;
    int failure;
    int64_t status;

#if defined(_WIN32)
    HANDLE wake;
#elif defined(__APPLE__)
    void *queue;
    // For each of the queue's buffers, 'read' as it was filled.
    uint64_t filled[AUDIO_QUEUE_BUFFERS];
#else
    void *pcm;
#endif
};

// Up to 'frames' queued frames into the device's buffer, silence after
// them, every sample clipped to -1..1: how many were queued. The device
// side's one step.
static int64_t audio_pull(AudioStream *out, float *into, int64_t frames) {
    uint64_t read = out->read;
    uint64_t written = __atomic_load_n(&out->written, __ATOMIC_ACQUIRE);
    int64_t queued = (int64_t)(written - read);
    int64_t take = queued < frames ? queued : frames;
    int channels = out->channels;
    for (int64_t i = 0; i < take; i++) {
        const float *frame = out->ring + ((read + (uint64_t)i) % (uint64_t)out->capacity) * (uint64_t)channels;
        for (int c = 0; c < channels; c++) {
            float s = frame[c];
            into[i * channels + c] = s > 1.0f ? 1.0f : (s < -1.0f ? -1.0f : s);
        }
    }

    memset(into + take * channels, 0, (size_t)((frames - take) * channels) * sizeof(float));
    __atomic_store_n(&out->read, read + (uint64_t)take, __ATOMIC_RELEASE);
    return take;
}

#if !defined(__APPLE__)
// So many frames handed to the device, the first 'queued' of them the ring's.
static void audio_handed(AudioStream *out, int64_t frames, int64_t queued) {
    if (queued > 0) {
        out->sounding = out->handed + (uint64_t)queued;
    }

    out->handed += (uint64_t)frames;
}

// The device has so many of the frames handed to it still to play: with none
// of the ring's among them, all that was read is heard.
static void audio_waiting(AudioStream *out, int64_t frames) {
    if (out->handed - out->sounding >= (uint64_t)frames) {
        __atomic_store_n(&out->heard, out->read, __ATOMIC_RELEASE);
    }
}
#endif

// The device's frames into the ring, as many as there is room for, the rest
// counted as dropped; silence where 'from' is NULL: the device side's one
// step, recording.
static void audio_push(AudioStream *in, const float *from, int64_t frames) {
    uint64_t written = in->written;
    uint64_t read = __atomic_load_n(&in->read, __ATOMIC_ACQUIRE);
    int64_t room = in->capacity - (int64_t)(written - read);
    int64_t take = room < frames ? room : frames;
    int channels = in->channels;
    for (int64_t i = 0; i < take; i++) {
        float *frame = in->ring + ((written + (uint64_t)i) % (uint64_t)in->capacity) * (uint64_t)channels;
        if (from == NULL) {
            memset(frame, 0, (size_t)channels * sizeof(float));
        } else {
            memcpy(frame, from + i * channels, (size_t)channels * sizeof(float));
        }
    }

    if (take < frames) {
        __atomic_fetch_add(&in->dropped, (uint64_t)(frames - take), __ATOMIC_RELAXED);
    }

    __atomic_store_n(&in->written, written + (uint64_t)take, __ATOMIC_RELEASE);
}

static int audio_state(AudioStream *out) {
    return __atomic_load_n(&out->state, __ATOMIC_ACQUIRE);
}

static void audio_set_state(AudioStream *out, int state) {
    __atomic_store_n(&out->state, state, __ATOMIC_RELEASE);
}

// The device side failed to open: why, for the opener.
static void audio_fail(AudioStream *out, int failure, int64_t status) {
    out->failure = failure;
    out->status = status;
    audio_set_state(out, AUDIO_STOPPED);
}

// The state moved from one to another, unless it has moved on meanwhile: the
// device side may end, its device gone, as the program closes the stream.
static bool audio_move_state(AudioStream *out, int from, int to) {
    return __atomic_compare_exchange_n(&out->state, &from, to, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE);
}

// Until the device side has opened the device or failed to: whether it
// opened, also where the device has gone again since.
static bool audio_wait_open(AudioStream *out) {
    while (audio_state(out) == AUDIO_OPENING) {
        sable_time_sleep(1000000);
    }

    return out->failure == 0;
}

// Until the device side's thread has finished.
static void audio_wait_stopped(AudioStream *out) {
    while (audio_state(out) != AUDIO_STOPPED) {
        sable_time_sleep(1000000);
    }
}

#endif

#if defined(_WIN32)
// ---- WASAPI ----------------------------------------------------------------

// The GUIDs, here rather than from uuid.lib.
static const GUID audio_clsid_enumerator = {0xBCDE0395, 0xE52F, 0x467C, {0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E}};
static const GUID audio_iid_enumerator = {0xA95664D2, 0x9614, 0x4F35, {0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6}};
static const GUID audio_iid_client = {0x1CB9AD4C, 0xDBFA, 0x4C32, {0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2}};
static const GUID audio_iid_render = {0xF294ACFC, 0x3146, 0x4483, {0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2}};
static const GUID audio_iid_capture = {0xC8ADBD64, 0xE71E, 0x48A0, {0xA4, 0xDE, 0x18, 0x5C, 0x39, 0x5C, 0xD3, 0x17}};

typedef struct {
    HRESULT (WINAPI *initialize)(LPVOID, DWORD);
    void (WINAPI *uninitialize)(void);
    HRESULT (WINAPI *create)(REFCLSID, LPUNKNOWN, DWORD, REFIID, LPVOID *);
} AudioCom;

static bool audio_com(AudioCom *com) {
    HMODULE ole = LoadLibraryExW(L"ole32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (ole == NULL) {
        return false;
    }

    *(FARPROC *)&com->initialize = GetProcAddress(ole, "CoInitializeEx");
    *(FARPROC *)&com->uninitialize = GetProcAddress(ole, "CoUninitialize");
    *(FARPROC *)&com->create = GetProcAddress(ole, "CoCreateInstance");
    return com->initialize != NULL && com->uninitialize != NULL && com->create != NULL;
}

// Whether the device's side is to end after such a result: the device is
// gone, or its service, or whatever else is wrong with it. Only for these
// two it is not, which say to ask again later: AUDCLNT_E_BUFFER_ERROR, no
// buffer to be had now, and AUDCLNT_E_BUFFER_OPERATION_PENDING, a stream
// being reset.
static bool audio_ends(HRESULT result) {
    return FAILED(result) && result != (HRESULT)0x88890018 && result != (HRESULT)0x8889000B;
}

// Recording: what the device has taken into the ring, each time it signals,
// until the stream is closed or the device gone.
static void audio_capture(AudioStream *in, IAudioCaptureClient *capture) {
    HRESULT result = S_OK;
    while (audio_state(in) == AUDIO_RUNNING && !audio_ends(result)) {
        WaitForSingleObject(in->wake, 100);
        UINT32 packet = 0;
        while (SUCCEEDED(result = IAudioCaptureClient_GetNextPacketSize(capture, &packet)) && packet > 0) {
            BYTE *data = NULL;
            UINT32 frames = 0;
            DWORD flags = 0;
            result = IAudioCaptureClient_GetBuffer(capture, &data, &frames, &flags, NULL, NULL);
            if (FAILED(result)) {
                break;
            }

            audio_push(in, (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 ? NULL : (const float *)data, frames);
            result = IAudioCaptureClient_ReleaseBuffer(capture, frames);
            if (FAILED(result)) {
                break;
            }
        }
    }
}

// Playing: the device's buffer of 'size' frames topped up each time it
// signals, until the stream is closed or the device gone.
static void audio_render(AudioStream *out, IAudioClient *client, IAudioRenderClient *render, UINT32 size) {
    HRESULT result = S_OK;
    while (audio_state(out) == AUDIO_RUNNING && !audio_ends(result)) {
        WaitForSingleObject(out->wake, 100);
        UINT32 padding = 0;
        result = IAudioClient_GetCurrentPadding(client, &padding);
        if (FAILED(result)) {
            continue;
        }

        audio_waiting(out, padding);
        UINT32 room = size - padding;
        BYTE *data = NULL;
        if (room > 0 && SUCCEEDED(result = IAudioRenderClient_GetBuffer(render, room, &data))) {
            audio_handed(out, room, audio_pull(out, (float *)data, room));
            result = IAudioRenderClient_ReleaseBuffer(render, room, 0);
        }
    }
}

// The device side: the device opened in the thread's own apartment, then
// its buffer topped up, or emptied when recording, each time it signals,
// until the stream is closed.
static void audio_run(void *argument) {
    AudioStream *out = argument;
    AudioCom com;
    if (!audio_com(&com)) {
        audio_fail(out, AUDIO_UNSUPPORTED, 0);
        return;
    }

    HRESULT result = com.initialize(NULL, COINIT_MULTITHREADED);
    bool uninitialize = SUCCEEDED(result);
    IMMDeviceEnumerator *enumerator = NULL;
    IMMDevice *device = NULL;
    IAudioClient *client = NULL;
    IAudioRenderClient *render = NULL;
    IAudioCaptureClient *capture = NULL;
    UINT32 size = 0;
    result = com.create(&audio_clsid_enumerator, NULL, CLSCTX_ALL, &audio_iid_enumerator, (void **)&enumerator);
    if (SUCCEEDED(result)) {
        result = IMMDeviceEnumerator_GetDefaultAudioEndpoint(enumerator, out->capture ? eCapture : eRender, eConsole, &device);
    }

    int failure = result == (HRESULT)0x80070490 ? AUDIO_NO_DEVICE : AUDIO_FAILED;
    if (SUCCEEDED(result)) {
        result = IMMDevice_Activate(device, &audio_iid_client, CLSCTX_ALL, NULL, (void **)&client);
    }

    if (SUCCEEDED(result)) {
        WAVEFORMATEX format = {0};
        format.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
        format.nChannels = (WORD)out->channels;
        format.nSamplesPerSec = (DWORD)out->rate;
        format.wBitsPerSample = 32;
        format.nBlockAlign = (WORD)(out->channels * 4);
        format.nAvgBytesPerSec = format.nSamplesPerSec * format.nBlockAlign;
        // Event-driven, converting the rate and channels to the mix's.
        DWORD flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | 0x80000000 | 0x08000000;
        result = IAudioClient_Initialize(client, AUDCLNT_SHAREMODE_SHARED, flags, 500000, 0, &format, NULL);
    }

    if (SUCCEEDED(result)) {
        result = IAudioClient_GetBufferSize(client, &size);
    }

    if (SUCCEEDED(result)) {
        out->wake = CreateEventW(NULL, FALSE, FALSE, NULL);
        result = out->wake == NULL ? E_FAIL : IAudioClient_SetEventHandle(client, out->wake);
    }

    if (SUCCEEDED(result)) {
        result = out->capture ? IAudioClient_GetService(client, &audio_iid_capture, (void **)&capture)
                              : IAudioClient_GetService(client, &audio_iid_render, (void **)&render);
    }

    if (SUCCEEDED(result)) {
        result = IAudioClient_Start(client);
    }

    if (FAILED(result)) {
        if (render != NULL) {
            IAudioRenderClient_Release(render);
        }

        if (capture != NULL) {
            IAudioCaptureClient_Release(capture);
        }

        if (client != NULL) {
            IAudioClient_Release(client);
        }

        if (device != NULL) {
            IMMDevice_Release(device);
        }

        if (enumerator != NULL) {
            IMMDeviceEnumerator_Release(enumerator);
        }

        if (out->wake != NULL) {
            CloseHandle(out->wake);
        }

        if (uninitialize) {
            com.uninitialize();
        }

        audio_fail(out, failure, (int64_t)(uint32_t)result);
        return;
    }

    thread_set_name("sable audio");
    thread_set_priority(2);
    audio_set_state(out, AUDIO_RUNNING);
    if (out->capture) {
        audio_capture(out, capture);
    } else {
        audio_render(out, client, render, size);
    }

    IAudioClient_Stop(client);
    if (render != NULL) {
        IAudioRenderClient_Release(render);
    }

    if (capture != NULL) {
        IAudioCaptureClient_Release(capture);
    }

    IAudioClient_Release(client);
    IMMDevice_Release(device);
    IMMDeviceEnumerator_Release(enumerator);
    if (uninitialize) {
        com.uninitialize();
    }

    audio_set_state(out, AUDIO_STOPPED);
}

static bool audio_start(AudioStream *out) {
    if (!thread_start_sized(audio_run, out, 256 * 1024)) {
        audio_fail(out, AUDIO_FAILED, 0);
        return false;
    }

    return audio_wait_open(out);
}

static void audio_stop(AudioStream *out) {
    if (audio_move_state(out, AUDIO_RUNNING, AUDIO_STOPPING)) {
        SetEvent(out->wake);
    }

    // The device side may have ended by itself: the event is closed here,
    // where it is signaled.
    audio_wait_stopped(out);
    CloseHandle(out->wake);
}

#elif defined(__APPLE__)
// ---- Audio Queue Services --------------------------------------------------

// AudioStreamBasicDescription, as CoreAudioTypes lays it out.
typedef struct {
    double rate;
    uint32_t format;
    uint32_t flags;
    uint32_t bytes_per_packet;
    uint32_t frames_per_packet;
    uint32_t bytes_per_frame;
    uint32_t channels;
    uint32_t bits;
    uint32_t reserved;
} AudioDescription;

// AudioQueueBuffer, as AudioQueue.h lays it out.
typedef struct {
    uint32_t capacity;
    void *data;
    uint32_t size;
    void *user;
    uint32_t descriptions_capacity;
    void *descriptions;
    uint32_t descriptions_count;
} AudioQueueBufferRecord;

typedef void (*AudioQueueCallback)(void *, void *, AudioQueueBufferRecord *);
typedef void (*AudioQueueInputCallback)(void *, void *, AudioQueueBufferRecord *, const void *, uint32_t, const void *);

typedef void (*AudioQueueListener)(void *, void *, uint32_t);

typedef struct {
    int (*create)(const AudioDescription *, AudioQueueCallback, void *, void *, void *, uint32_t, void **);
    int (*create_input)(const AudioDescription *, AudioQueueInputCallback, void *, void *, void *, uint32_t, void **);
    int (*allocate)(void *, uint32_t, AudioQueueBufferRecord **);
    int (*enqueue)(void *, void *, uint32_t, const void *);
    int (*start)(void *, const void *);
    int (*stop)(void *, unsigned char);
    int (*dispose)(void *, unsigned char);
    int (*listen)(void *, uint32_t, AudioQueueListener, void *);
    int (*property)(void *, uint32_t, void *, uint32_t *);
} AudioQueueCalls;

enum {
    AUDIO_QUEUE_FRAMES = 1024,
    AUDIO_QUEUE_IS_RUNNING = 0x6171726E,  // 'aqrn'
};

static bool audio_queue_calls(AudioQueueCalls *calls) {
    void *toolbox = dlopen("/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox", RTLD_LAZY | RTLD_LOCAL);
    if (toolbox == NULL) {
        return false;
    }

    *(void **)&calls->create = dlsym(toolbox, "AudioQueueNewOutput");
    *(void **)&calls->create_input = dlsym(toolbox, "AudioQueueNewInput");
    *(void **)&calls->allocate = dlsym(toolbox, "AudioQueueAllocateBuffer");
    *(void **)&calls->enqueue = dlsym(toolbox, "AudioQueueEnqueueBuffer");
    *(void **)&calls->start = dlsym(toolbox, "AudioQueueStart");
    *(void **)&calls->stop = dlsym(toolbox, "AudioQueueStop");
    *(void **)&calls->dispose = dlsym(toolbox, "AudioQueueDispose");
    *(void **)&calls->listen = dlsym(toolbox, "AudioQueueAddPropertyListener");
    *(void **)&calls->property = dlsym(toolbox, "AudioQueueGetProperty");
    return calls->create != NULL && calls->create_input != NULL && calls->allocate != NULL && calls->enqueue != NULL && calls->start != NULL
        && calls->stop != NULL && calls->dispose != NULL && calls->listen != NULL && calls->property != NULL;
}

static AudioQueueCalls audio_calls;

// A buffer the queue did not take, on its own thread, as it takes none any
// more: the device is gone. Not said of a stream that is being closed.
static void audio_queue_ended(AudioStream *out) {
    if (!audio_move_state(out, AUDIO_RUNNING, AUDIO_STOPPED)) {
        audio_move_state(out, AUDIO_OPENING, AUDIO_STOPPED);
    }
}

// The queue started, or stopped by itself, on a thread of the system's.
static void audio_queue_changed(void *user, void *queue, uint32_t property) {
    uint32_t running = 1;
    uint32_t size = sizeof running;
    if (property == AUDIO_QUEUE_IS_RUNNING && audio_calls.property(queue, property, &running, &size) == 0 && running == 0) {
        audio_move_state(user, AUDIO_RUNNING, AUDIO_STOPPED);
    }
}

// Playing, a buffer filled and given to the queue: the system's status.
static int audio_queue_put(AudioStream *out, void *queue, AudioQueueBufferRecord *buffer) {
    audio_pull(out, buffer->data, AUDIO_QUEUE_FRAMES);
    *(uint64_t *)buffer->user = out->read;
    buffer->size = (uint32_t)(AUDIO_QUEUE_FRAMES * out->channels * sizeof(float));
    return audio_calls.enqueue(queue, buffer, 0, NULL);
}

// The device side, on the queue's own thread: a buffer played, filled again.
static void audio_queue_fill(void *user, void *queue, AudioQueueBufferRecord *buffer) {
    AudioStream *out = user;
    if (audio_state(out) != AUDIO_RUNNING && audio_state(out) != AUDIO_OPENING) {
        return;
    }

    // The queue gives its buffers back in the order it played them.
    __atomic_store_n(&out->heard, *(uint64_t *)buffer->user, __ATOMIC_RELEASE);
    if (audio_queue_put(out, queue, buffer) != 0) {
        audio_queue_ended(out);
    }
}

// Recording, on the queue's own thread: a buffer filled, its frames taken
// into the ring and the buffer given back.
static void audio_queue_take(void *user, void *queue, AudioQueueBufferRecord *buffer, const void *start, uint32_t packets, const void *descriptions) {
    (void)start, (void)packets, (void)descriptions;
    AudioStream *in = user;
    if (audio_state(in) != AUDIO_RUNNING && audio_state(in) != AUDIO_OPENING) {
        return;
    }

    audio_push(in, buffer->data, (int64_t)(buffer->size / (uint32_t)(in->channels * (int)sizeof(float))));
    if (audio_calls.enqueue(queue, buffer, 0, NULL) != 0) {
        audio_queue_ended(in);
    }
}

static bool audio_start(AudioStream *out) {
    if (!audio_queue_calls(&audio_calls)) {
        audio_fail(out, AUDIO_UNSUPPORTED, 0);
        return false;
    }

    AudioDescription description = {
        .rate = out->rate,
        .format = 0x6C70636D,  // 'lpcm'
        .flags = 1 | 8,        // float, packed
        .bytes_per_packet = (uint32_t)(4 * out->channels),
        .frames_per_packet = 1,
        .bytes_per_frame = (uint32_t)(4 * out->channels),
        .channels = (uint32_t)out->channels,
        .bits = 32,
    };
    int status = out->capture ? audio_calls.create_input(&description, audio_queue_take, out, NULL, NULL, 0, &out->queue)
                              : audio_calls.create(&description, audio_queue_fill, out, NULL, NULL, 0, &out->queue);
    for (int i = 0; status == 0 && i < AUDIO_QUEUE_BUFFERS; i++) {
        AudioQueueBufferRecord *buffer = NULL;
        status = audio_calls.allocate(out->queue, (uint32_t)(AUDIO_QUEUE_FRAMES * out->channels * sizeof(float)), &buffer);
        if (status == 0 && out->capture) {
            status = audio_calls.enqueue(out->queue, buffer, 0, NULL);
        } else if (status == 0) {
            buffer->user = &out->filled[i];
            status = audio_queue_put(out, out->queue, buffer);
        }
    }

    if (status == 0) {
        status = audio_calls.listen(out->queue, AUDIO_QUEUE_IS_RUNNING, audio_queue_changed, out);
    }

    if (status == 0) {
        status = audio_calls.start(out->queue, NULL);
    }

    if (status != 0) {
        if (out->queue != NULL) {
            audio_calls.dispose(out->queue, 1);
        }

        audio_fail(out, AUDIO_FAILED, status);
        return false;
    }

    // Unless its thread has said already that it ended.
    audio_move_state(out, AUDIO_OPENING, AUDIO_RUNNING);
    return true;
}

// Called once, as the stream is closed; the queue is given back also where
// it has stopped by itself.
static void audio_stop(AudioStream *out) {
    audio_set_state(out, AUDIO_STOPPING);
    audio_calls.stop(out->queue, 1);
    audio_calls.dispose(out->queue, 1);
    audio_set_state(out, AUDIO_STOPPED);
}

#elif defined(__linux__) && !defined(__ANDROID__)
// ---- ALSA ------------------------------------------------------------------

typedef struct {
    int (*open)(void **, const char *, int, int);
    int (*set_params)(void *, int, int, unsigned int, unsigned int, int, unsigned int);
    long (*write)(void *, const void *, unsigned long);
    long (*read)(void *, void *, unsigned long);
    int (*recover)(void *, int, int);
    int (*delay)(void *, long *);
    int (*drop)(void *);
    int (*close)(void *);
} AudioAlsa;

static AudioAlsa audio_alsa;

enum { AUDIO_ALSA_FRAMES = 480 };

static bool audio_alsa_calls(AudioAlsa *calls) {
    void *library = dlopen("libasound.so.2", RTLD_NOW | RTLD_LOCAL);
    if (library == NULL) {
        return false;
    }

    *(void **)&calls->open = dlsym(library, "snd_pcm_open");
    *(void **)&calls->set_params = dlsym(library, "snd_pcm_set_params");
    *(void **)&calls->write = dlsym(library, "snd_pcm_writei");
    *(void **)&calls->read = dlsym(library, "snd_pcm_readi");
    *(void **)&calls->recover = dlsym(library, "snd_pcm_recover");
    *(void **)&calls->delay = dlsym(library, "snd_pcm_delay");
    *(void **)&calls->drop = dlsym(library, "snd_pcm_drop");
    *(void **)&calls->close = dlsym(library, "snd_pcm_close");
    return calls->open != NULL && calls->set_params != NULL && calls->write != NULL && calls->read != NULL && calls->recover != NULL
        && calls->delay != NULL && calls->drop != NULL && calls->close != NULL;
}

// Why ALSA opened no device: there is none, or it says something else of it,
// as that another program holds it (EBUSY) or that the user may not (EACCES).
static int audio_alsa_failure(int status) {
    return status == -ENOENT || status == -ENODEV || status == -ENXIO ? AUDIO_NO_DEVICE : AUDIO_FAILED;
}

// The device side: periods written as the device takes them, or read as it
// gives them, the device pacing the thread, until the stream is closed or
// the device fails.
static void audio_run(void *argument) {
    AudioStream *out = argument;
    float *period = malloc((size_t)(AUDIO_ALSA_FRAMES * out->channels) * sizeof(float));
    if (period == NULL) {
        audio_fail(out, AUDIO_FAILED, 0);
        return;
    }

    // SND_PCM_STREAM_PLAYBACK is 0, SND_PCM_STREAM_CAPTURE 1.
    int status = audio_alsa.open(&out->pcm, "default", out->capture ? 1 : 0, 0);
    if (status < 0) {
        free(period);
        audio_fail(out, audio_alsa_failure(status), status);
        return;
    }

    // Float, little-endian; interleaved; resampled by ALSA where need be;
    // a tenth of a second of latency.
    status = audio_alsa.set_params(out->pcm, 14, 3, (unsigned int)out->channels, (unsigned int)out->rate, 1, 100000);
    if (status < 0) {
        audio_alsa.close(out->pcm);
        free(period);
        audio_fail(out, AUDIO_FAILED, status);
        return;
    }

    thread_set_name("sable audio");
    thread_set_priority(2);
    audio_set_state(out, AUDIO_RUNNING);
    while (audio_state(out) == AUDIO_RUNNING && out->capture) {
        long got = audio_alsa.read(out->pcm, period, AUDIO_ALSA_FRAMES);
        if (got > 0) {
            audio_push(out, period, got);
        } else if (got < 0 && audio_alsa.recover(out->pcm, (int)got, 1) < 0) {
            break;
        }
    }

    bool plays = !out->capture;
    while (plays && audio_state(out) == AUDIO_RUNNING) {
        // The whole period, also where the device takes a part of it, or none
        // of it as it had run dry.
        int64_t queued = audio_pull(out, period, AUDIO_ALSA_FRAMES);
        for (long done = 0; plays && done < AUDIO_ALSA_FRAMES && audio_state(out) == AUDIO_RUNNING;) {
            long written = audio_alsa.write(out->pcm, period + done * out->channels, (unsigned long)(AUDIO_ALSA_FRAMES - done));
            if (written >= 0) {
                done += written;
            } else {
                plays = audio_alsa.recover(out->pcm, (int)written, 1) >= 0;
            }
        }

        // One that has run dry again says so rather than how many are left.
        audio_handed(out, AUDIO_ALSA_FRAMES, queued);
        long waiting = 0;
        audio_waiting(out, audio_alsa.delay(out->pcm, &waiting) == 0 && waiting > 0 ? waiting : 0);
    }

    audio_alsa.drop(out->pcm);
    audio_alsa.close(out->pcm);
    free(period);
    audio_set_state(out, AUDIO_STOPPED);
}

static bool audio_start(AudioStream *out) {
    if (!audio_alsa_calls(&audio_alsa)) {
        audio_fail(out, AUDIO_UNSUPPORTED, 0);
        return false;
    }

    if (!thread_start_sized(audio_run, out, 256 * 1024)) {
        audio_fail(out, AUDIO_FAILED, 0);
        return false;
    }

    return audio_wait_open(out);
}

static void audio_stop(AudioStream *out) {
    audio_move_state(out, AUDIO_RUNNING, AUDIO_STOPPING);
    audio_wait_stopped(out);
}
#endif

#if SABLE_AUDIO

static int64_t audio_open(int64_t rate, int64_t channels, int64_t frames, bool capture) {
    // No ring whose size in bytes, or rate, does not fit.
    if (rate > INT32_MAX || frames <= 0 || frames > (int64_t)(PTRDIFF_MAX / sizeof(float)) / channels) {
        audio_status = 0;
        return AUDIO_FAILED;
    }

    AudioStream *out = calloc(1, sizeof(AudioStream));
    float *ring = out == NULL ? NULL : malloc((size_t)(frames * channels) * sizeof(float));
    if (ring == NULL) {
        free(out);
        audio_status = 0;
        return AUDIO_FAILED;
    }

    out->ring = ring;
    out->capacity = frames;
    out->channels = (int)channels;
    out->rate = (int)rate;
    out->capture = capture;
    if (!audio_start(out)) {
        int failure = out->failure;
        audio_status = out->status;
        free(out->ring);
        free(out);
        return failure;
    }

    return (int64_t)(intptr_t)out;
}

int64_t sable_audio_output_open(int64_t rate, int64_t channels, int64_t frames) {
    return audio_open(rate, channels, frames, false);
}

int64_t sable_audio_input_open(int64_t rate, int64_t channels, int64_t frames) {
    return audio_open(rate, channels, frames, true);
}

// Up to 'frames' recorded frames, as many as there are: how many.
int64_t sable_audio_input_read(int64_t input, float *into, int64_t frames) {
    AudioStream *in = (AudioStream *)(intptr_t)input;
    uint64_t read = in->read;
    uint64_t written = __atomic_load_n(&in->written, __ATOMIC_ACQUIRE);
    int64_t queued = (int64_t)(written - read);
    int64_t take = queued < frames ? queued : frames;
    int channels = in->channels;
    for (int64_t i = 0; i < take; i++) {
        const float *frame = in->ring + ((read + (uint64_t)i) % (uint64_t)in->capacity) * (uint64_t)channels;
        memcpy(into + i * channels, frame, (size_t)channels * sizeof(float));
    }

    __atomic_store_n(&in->read, read + (uint64_t)take, __ATOMIC_RELEASE);
    return take;
}

int64_t sable_audio_input_available(int64_t input) {
    AudioStream *in = (AudioStream *)(intptr_t)input;
    return (int64_t)(__atomic_load_n(&in->written, __ATOMIC_ACQUIRE) - in->read);
}

int64_t sable_audio_input_dropped(int64_t input) {
    AudioStream *in = (AudioStream *)(intptr_t)input;
    return (int64_t)__atomic_load_n(&in->dropped, __ATOMIC_RELAXED);
}

// Until 'frames' recorded frames are there to read, or the device side has
// stopped: whether they are.
bool sable_audio_input_wait(int64_t input, int64_t frames) {
    AudioStream *in = (AudioStream *)(intptr_t)input;
    while (sable_audio_input_available(input) < frames && audio_state(in) == AUDIO_RUNNING) {
        sable_time_sleep(1000000);
    }

    return sable_audio_input_available(input) >= frames;
}

// Whether the device side still runs.
bool sable_audio_running(int64_t stream) {
    return audio_state((AudioStream *)(intptr_t)stream) == AUDIO_RUNNING;
}

// Every frame queued, waiting while the ring is full; dropped if the
// device side stops meanwhile.
void sable_audio_output_write(int64_t output, const float *samples, int64_t frames) {
    AudioStream *out = (AudioStream *)(intptr_t)output;
    uint64_t written = out->written;
    int channels = out->channels;
    while (frames > 0) {
        uint64_t read = __atomic_load_n(&out->read, __ATOMIC_ACQUIRE);
        int64_t room = out->capacity - (int64_t)(written - read);
        if (room == 0) {
            if (audio_state(out) != AUDIO_RUNNING) {
                return;
            }

            sable_time_sleep(1000000);
            continue;
        }

        int64_t take = room < frames ? room : frames;
        for (int64_t i = 0; i < take; i++) {
            float *frame = out->ring + ((written + (uint64_t)i) % (uint64_t)out->capacity) * (uint64_t)channels;
            memcpy(frame, samples + i * channels, (size_t)channels * sizeof(float));
        }

        written += (uint64_t)take;
        samples += take * channels;
        frames -= take;
        __atomic_store_n(&out->written, written, __ATOMIC_RELEASE);
    }
}

int64_t sable_audio_output_queued(int64_t output) {
    AudioStream *out = (AudioStream *)(intptr_t)output;
    return (int64_t)(out->written - __atomic_load_n(&out->read, __ATOMIC_ACQUIRE));
}

int64_t sable_audio_output_played(int64_t output) {
    AudioStream *out = (AudioStream *)(intptr_t)output;
    return (int64_t)__atomic_load_n(&out->read, __ATOMIC_ACQUIRE);
}

// Until every frame queued has been played, not only handed to the device,
// or the device side has stopped.
void sable_audio_output_drain(int64_t output) {
    AudioStream *out = (AudioStream *)(intptr_t)output;
    while (__atomic_load_n(&out->heard, __ATOMIC_ACQUIRE) < out->written && audio_state(out) == AUDIO_RUNNING) {
        sable_time_sleep(1000000);
    }
}

void sable_audio_output_close(int64_t output) {
    AudioStream *out = (AudioStream *)(intptr_t)output;
    audio_stop(out);
    free(out->ring);
    free(out);
}

#else

int64_t sable_audio_output_open(int64_t rate, int64_t channels, int64_t frames) {
    (void)rate, (void)channels, (void)frames;
    audio_status = 0;
    return AUDIO_UNSUPPORTED;
}

int64_t sable_audio_input_open(int64_t rate, int64_t channels, int64_t frames) {
    (void)rate, (void)channels, (void)frames;
    audio_status = 0;
    return AUDIO_UNSUPPORTED;
}

int64_t sable_audio_input_read(int64_t input, float *into, int64_t frames) {
    (void)input, (void)into, (void)frames;
    return 0;
}

int64_t sable_audio_input_available(int64_t input) {
    (void)input;
    return 0;
}

int64_t sable_audio_input_dropped(int64_t input) {
    (void)input;
    return 0;
}

bool sable_audio_input_wait(int64_t input, int64_t frames) {
    (void)input, (void)frames;
    return false;
}

bool sable_audio_running(int64_t stream) {
    (void)stream;
    return false;
}

void sable_audio_output_write(int64_t output, const float *samples, int64_t frames) {
    (void)output, (void)samples, (void)frames;
}

int64_t sable_audio_output_queued(int64_t output) {
    (void)output;
    return 0;
}

int64_t sable_audio_output_played(int64_t output) {
    (void)output;
    return 0;
}

void sable_audio_output_drain(int64_t output) {
    (void)output;
}

void sable_audio_output_close(int64_t output) {
    (void)output;
}

#endif

int64_t sable_audio_last_status(void) {
    return audio_status;
}

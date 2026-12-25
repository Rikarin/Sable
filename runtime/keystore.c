// The system's stores of certificates and of secrets, for Sable.Crypto.X509's
// SystemCertificateStore and Sable.Crypto's SecretStore: on Windows the
// current user's certificate stores and Credential Manager, on macOS the
// keychains, on Linux the kernel's keyring of the user (secrets only; not
// on Android, whose apps' seccomp filter kills a program that asks).
// Elsewhere, and under WASI and on iOS, there are none. The libraries are
// loaded only here, as trust.c loads them. Part of sable_runtime.c, after
// trust.c, whose TrustBlock and trust_append it uses.
//
// What crosses is integers: addresses and lengths of UTF-8 names and of
// bytes, so that the library calls these by name, as '@builtin's that need
// no entry in the compiler's table.

// What the secrets' functions give where they do not give a length.
#define KEYSTORE_UNSUPPORTED (-1)
#define KEYSTORE_FAILED (-2)
#define KEYSTORE_NOT_FOUND (-3)

// Accounts' names on their way to the library, each ended by a zero: written
// as long as there is room, counted all the same.
typedef struct {
    char *bytes;
    int64_t capacity, length;
} KeystoreNames;

#if (defined(__APPLE__) && TARGET_OS_OSX) || defined(_WIN32) || (defined(__linux__) && !defined(__ANDROID__))
// KEYSTORE_FAILED with the system's code (GetLastError's, an OSStatus,
// errno's) above its low byte, which SecretStore.sb takes out again.
static int64_t keystore_failure(uint32_t code) {
    return KEYSTORE_FAILED - ((int64_t)code << 8);
}

static void keystore_name(KeystoreNames *names, const char *name, size_t length) {
    if (names->length + (int64_t)length < names->capacity) {
        memcpy(names->bytes + names->length, name, length);
        names->bytes[names->length + (int64_t)length] = 0;
    }

    names->length += (int64_t)length + 1;
}
#endif

#if defined(_WIN32) || (defined(__linux__) && !defined(__ANDROID__))
// Whether the byte stands for itself in a secret's name (keystore_joined).
static bool keystore_is_plain(unsigned char byte) {
    return (byte >= 'a' && byte <= 'z') || (byte >= '0' && byte <= '9') || byte == '.' || byte == '_' || byte == '-' || byte == '@';
}

// The one name a secret has where the system keeps it by one: the service,
// a slash, and the account. In both, every byte but a lower-case letter, a
// digit, '.', '_', '-' and '@' is '%' and its two hexadecimal digits: no two
// pairs give one name, a slash within one of them being written so, and
// Windows, which takes names that differ in case for one, is given no
// upper-case letter. In memory to free, ended by a zero; NULL if there is
// none.
static char *keystore_joined(const char *service, long service_length, const char *account, long account_length) {
    char *joined = malloc(((size_t)service_length + (size_t)account_length) * 3 + 2);
    if (joined == NULL) {
        return NULL;
    }

    char *to = joined;
    for (int part = 0; part < 2; part++) {
        const char *from = part == 0 ? service : account;
        long length = part == 0 ? service_length : account_length;
        for (long i = 0; i < length; i++) {
            unsigned char byte = (unsigned char)from[i];
            if (keystore_is_plain(byte)) {
                *to++ = (char)byte;
            } else {
                *to++ = '%';
                *to++ = "0123456789abcdef"[byte >> 4];
                *to++ = "0123456789abcdef"[byte & 15];
            }
        }

        *to++ = part == 0 ? '/' : 0;
    }

    return joined;
}
#endif

#if defined(__APPLE__) && TARGET_OS_OSX

#include <dlfcn.h>

typedef const void *KeyRef;

// What is called of the two frameworks, and the constants they export.
typedef struct {
    void (*release)(KeyRef);
    KeyRef (*dictionary)(KeyRef, const void **, const void **, long, const void *, const void *);
    KeyRef (*string)(KeyRef, const unsigned char *, long, uint32_t, unsigned char);
    KeyRef (*data)(KeyRef, const unsigned char *, long);
    long (*data_length)(KeyRef);
    const unsigned char *(*data_bytes)(KeyRef);
    long (*array_count)(KeyRef);
    KeyRef (*array_at)(KeyRef, long);
    const void *(*dictionary_value)(KeyRef, const void *);
    long (*string_length)(KeyRef);
    long (*string_room)(long, uint32_t);
    unsigned char (*string_text)(KeyRef, char *, long, uint32_t);
    int (*copy_matching)(KeyRef, KeyRef *);
    int (*add)(KeyRef, KeyRef *);
    int (*update)(KeyRef, KeyRef);
    int (*remove)(KeyRef);
    int (*identity_certificate)(KeyRef, KeyRef *);
    KeyRef (*certificate_data)(KeyRef);
    const void *key_callbacks;
    const void *value_callbacks;
    KeyRef yes, class_key, identity, certificate, generic_password, limit, limit_all, limit_one, return_ref, return_data, return_attributes;
    KeyRef service, account, value_data;
} KeyCalls;

static bool keystore_calls(KeyCalls *calls) {
    void *cf = dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", RTLD_LAZY | RTLD_LOCAL);
    void *security = dlopen("/System/Library/Frameworks/Security.framework/Security", RTLD_LAZY | RTLD_LOCAL);
    if (cf == NULL || security == NULL) {
        return false;
    }

    struct { void **function; void *library; const char *name; } functions[] = {
        {(void **)&calls->release, cf, "CFRelease"},
        {(void **)&calls->dictionary, cf, "CFDictionaryCreate"},
        {(void **)&calls->string, cf, "CFStringCreateWithBytes"},
        {(void **)&calls->data, cf, "CFDataCreate"},
        {(void **)&calls->data_length, cf, "CFDataGetLength"},
        {(void **)&calls->data_bytes, cf, "CFDataGetBytePtr"},
        {(void **)&calls->array_count, cf, "CFArrayGetCount"},
        {(void **)&calls->array_at, cf, "CFArrayGetValueAtIndex"},
        {(void **)&calls->dictionary_value, cf, "CFDictionaryGetValue"},
        {(void **)&calls->string_length, cf, "CFStringGetLength"},
        {(void **)&calls->string_room, cf, "CFStringGetMaximumSizeForEncoding"},
        {(void **)&calls->string_text, cf, "CFStringGetCString"},
        {(void **)&calls->copy_matching, security, "SecItemCopyMatching"},
        {(void **)&calls->add, security, "SecItemAdd"},
        {(void **)&calls->update, security, "SecItemUpdate"},
        {(void **)&calls->remove, security, "SecItemDelete"},
        {(void **)&calls->identity_certificate, security, "SecIdentityCopyCertificate"},
        {(void **)&calls->certificate_data, security, "SecCertificateCopyData"},
        {(void **)&calls->key_callbacks, cf, "kCFTypeDictionaryKeyCallBacks"},
        {(void **)&calls->value_callbacks, cf, "kCFTypeDictionaryValueCallBacks"},
    };
    for (size_t i = 0; i < sizeof functions / sizeof functions[0]; i++) {
        *functions[i].function = dlsym(functions[i].library, functions[i].name);
        if (*functions[i].function == NULL) {
            return false;
        }
    }

    // The constants are variables, each holding the value.
    struct { KeyRef *value; void *library; const char *name; } constants[] = {
        {&calls->yes, cf, "kCFBooleanTrue"},
        {&calls->class_key, security, "kSecClass"},
        {&calls->identity, security, "kSecClassIdentity"},
        {&calls->certificate, security, "kSecClassCertificate"},
        {&calls->generic_password, security, "kSecClassGenericPassword"},
        {&calls->limit, security, "kSecMatchLimit"},
        {&calls->limit_all, security, "kSecMatchLimitAll"},
        {&calls->limit_one, security, "kSecMatchLimitOne"},
        {&calls->return_ref, security, "kSecReturnRef"},
        {&calls->return_data, security, "kSecReturnData"},
        {&calls->return_attributes, security, "kSecReturnAttributes"},
        {&calls->service, security, "kSecAttrService"},
        {&calls->account, security, "kSecAttrAccount"},
        {&calls->value_data, security, "kSecValueData"},
    };
    for (size_t i = 0; i < sizeof constants / sizeof constants[0]; i++) {
        KeyRef *found = (KeyRef *)dlsym(constants[i].library, constants[i].name);
        if (found == NULL || *found == NULL) {
            return false;
        }

        *constants[i].value = *found;
    }

    return true;
}

static KeyRef keystore_dictionary(const KeyCalls *calls, const void **keys, const void **values, long count) {
    return calls->dictionary(NULL, keys, values, count, calls->key_callbacks, calls->value_callbacks);
}

static bool keystore_add(const KeyCalls *calls, TrustBlock *block, KeyRef certificate) {
    KeyRef data = calls->certificate_data(certificate);
    if (data == NULL) {
        return true;
    }

    bool added = trust_append(block, true, calls->data_bytes(data), (size_t)calls->data_length(data));
    calls->release(data);
    return added;
}

// 0: the identities' certificates, those with a private key; 1: every
// certificate of the keychains. The roots and those distrusted are trust.c's.
static bool keystore_certificates(TrustBlock *block, int which) {
    KeyCalls calls;
    if (which > 1 || !keystore_calls(&calls)) {
        return false;
    }

    const void *keys[] = {calls.class_key, calls.limit, calls.return_ref};
    const void *values[] = {which == 0 ? calls.identity : calls.certificate, calls.limit_all, calls.yes};
    KeyRef query = keystore_dictionary(&calls, keys, values, 3);
    if (query == NULL) {
        return false;
    }

    KeyRef found = NULL;
    int status = calls.copy_matching(query, &found);
    calls.release(query);
    if (status != 0 || found == NULL) {
        // errSecItemNotFound: none.
        return status == -25300;
    }

    bool good = true;
    long count = calls.array_count(found);
    for (long i = 0; i < count && good; i++) {
        KeyRef item = calls.array_at(found, i);
        if (which == 0) {
            KeyRef certificate = NULL;
            if (calls.identity_certificate(item, &certificate) == 0 && certificate != NULL) {
                good = keystore_add(&calls, block, certificate);
                calls.release(certificate);
            }
        } else {
            good = keystore_add(&calls, block, item);
        }
    }

    calls.release(found);
    return good;
}

// The query of a generic password of a service and an account, with more
// keys and values after.
static KeyRef keystore_query(const KeyCalls *calls, const char *service, long service_length, const char *account, long account_length,
                             const void *key, const void *value, const void *key2, const void *value2) {
    KeyRef service_text = calls->string(NULL, (const unsigned char *)service, service_length, 0x08000100, 0);
    KeyRef account_text = calls->string(NULL, (const unsigned char *)account, account_length, 0x08000100, 0);
    KeyRef query = NULL;
    if (service_text != NULL && account_text != NULL) {
        const void *keys[] = {calls->class_key, calls->service, calls->account, key, key2};
        const void *values[] = {calls->generic_password, service_text, account_text, value, value2};
        long count = key == NULL ? 3 : key2 == NULL ? 4 : 5;
        query = keystore_dictionary(calls, keys, values, count);
    }

    if (service_text != NULL) {
        calls->release(service_text);
    }

    if (account_text != NULL) {
        calls->release(account_text);
    }

    return query;
}

static int64_t keystore_secret_delete(const char *service, long service_length, const char *account, long account_length) {
    KeyCalls calls;
    if (!keystore_calls(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    KeyRef query = keystore_query(&calls, service, service_length, account, account_length, NULL, NULL, NULL, NULL);
    if (query == NULL) {
        return KEYSTORE_FAILED;
    }

    int status = calls.remove(query);
    calls.release(query);
    return status == 0 ? 0 : status == -25300 ? KEYSTORE_NOT_FOUND : keystore_failure((uint32_t)status);
}

static int64_t keystore_secret_save(const char *service, long service_length, const char *account, long account_length, const unsigned char *bytes, long length) {
    KeyCalls calls;
    if (!keystore_calls(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    KeyRef data = calls.data(NULL, bytes, length);
    if (data == NULL) {
        return KEYSTORE_FAILED;
    }

    const void *keys[] = {calls.value_data}, *values[] = {data};
    KeyRef query = keystore_query(&calls, service, service_length, account, account_length, NULL, NULL, NULL, NULL);
    KeyRef change = keystore_dictionary(&calls, keys, values, 1);
    KeyRef item = keystore_query(&calls, service, service_length, account, account_length, calls.value_data, data, NULL, NULL);
    calls.release(data);
    int64_t result = KEYSTORE_FAILED;
    if (query != NULL && change != NULL && item != NULL) {
        // One that is there is given the new bytes in one call, which leaves
        // it as it was where it fails; it is added only where there is none.
        // One another program added in between (errSecDuplicateItem) is
        // there then.
        int status = calls.update(query, change);
        if (status == -25300) {
            status = calls.add(item, NULL);
            if (status == -25299) {
                status = calls.update(query, change);
            }
        }

        result = status == 0 ? 0 : keystore_failure((uint32_t)status);
    }

    KeyRef made[] = {query, change, item};
    for (int i = 0; i < 3; i++) {
        if (made[i] != NULL) {
            calls.release(made[i]);
        }
    }

    return result;
}

static int64_t keystore_secret_load(const char *service, long service_length, const char *account, long account_length, unsigned char *buffer, int64_t capacity) {
    KeyCalls calls;
    if (!keystore_calls(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    KeyRef query = keystore_query(&calls, service, service_length, account, account_length, calls.return_data, calls.yes, calls.limit, calls.limit_one);
    if (query == NULL) {
        return KEYSTORE_FAILED;
    }

    KeyRef found = NULL;
    int status = calls.copy_matching(query, &found);
    calls.release(query);
    if (status == -25300) {
        return KEYSTORE_NOT_FOUND;
    }

    if (status != 0 || found == NULL) {
        return keystore_failure((uint32_t)status);
    }

    int64_t length = (int64_t)calls.data_length(found);
    if (length <= capacity) {
        memcpy(buffer, calls.data_bytes(found), (size_t)length);
    }

    calls.release(found);
    return length;
}

static int64_t keystore_secret_accounts(const char *service, long service_length, KeystoreNames *names) {
    KeyCalls calls;
    if (!keystore_calls(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    KeyRef text = calls.string(NULL, (const unsigned char *)service, service_length, 0x08000100, 0);
    if (text == NULL) {
        return KEYSTORE_FAILED;
    }

    // What they are, not the secrets, which the user may be asked about.
    const void *keys[] = {calls.class_key, calls.service, calls.limit, calls.return_attributes};
    const void *values[] = {calls.generic_password, text, calls.limit_all, calls.yes};
    KeyRef query = keystore_dictionary(&calls, keys, values, 4);
    calls.release(text);
    if (query == NULL) {
        return KEYSTORE_FAILED;
    }

    KeyRef found = NULL;
    int status = calls.copy_matching(query, &found);
    calls.release(query);
    if (status == -25300) {
        return 0;
    }

    if (status != 0 || found == NULL) {
        return keystore_failure((uint32_t)status);
    }

    int64_t result = 0;
    long count = calls.array_count(found);
    for (long i = 0; i < count && result == 0; i++) {
        KeyRef account = calls.dictionary_value(calls.array_at(found, i), calls.account);
        if (account == NULL) {
            // Another program's, of no account.
            continue;
        }

        long room = calls.string_room(calls.string_length(account), 0x08000100) + 1;
        char *name = malloc((size_t)room);
        if (name == NULL) {
            result = KEYSTORE_FAILED;
        } else if (calls.string_text(account, name, room, 0x08000100)) {
            keystore_name(names, name, strlen(name));
        }

        free(name);
    }

    calls.release(found);
    return result;
}

#elif defined(_WIN32)

#include <wincred.h>

// 0 MY, 1 CA, 2 ROOT, 3 Disallowed: the current user's, which on Windows
// shows the machine's too.
static bool keystore_certificates(TrustBlock *block, int which) {
    static const wchar_t *const names[] = {L"MY", L"CA", L"ROOT", L"Disallowed"};
    if (which < 0 || which > 3) {
        return false;
    }

    HMODULE library = LoadLibraryExW(L"crypt32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (library == NULL) {
        return false;
    }

    HCERTSTORE (WINAPI *open)(HCRYPTPROV_LEGACY, LPCWSTR);
    PCCERT_CONTEXT (WINAPI *next)(HCERTSTORE, PCCERT_CONTEXT);
    BOOL (WINAPI *close)(HCERTSTORE, DWORD);
    *(FARPROC *)&open = GetProcAddress(library, "CertOpenSystemStoreW");
    *(FARPROC *)&next = GetProcAddress(library, "CertEnumCertificatesInStore");
    *(FARPROC *)&close = GetProcAddress(library, "CertCloseStore");
    if (open == NULL || next == NULL || close == NULL) {
        return false;
    }

    HCERTSTORE store = open(0, names[which]);
    if (store == NULL) {
        // A store the user does not have holds nothing.
        return true;
    }

    bool good = true;
    PCCERT_CONTEXT certificate = NULL;
    while (good && (certificate = next(store, certificate)) != NULL) {
        if ((certificate->dwCertEncodingType & X509_ASN_ENCODING) != 0) {
            good = trust_append(block, true, certificate->pbCertEncoded, certificate->cbCertEncoded);
        }
    }

    if (certificate != NULL) {
        // Let go of the one the loop stopped at.
        PCCERT_CONTEXT (WINAPI *duplicate_free)(PCCERT_CONTEXT);
        *(FARPROC *)&duplicate_free = GetProcAddress(library, "CertFreeCertificateContext");
        if (duplicate_free != NULL) {
            duplicate_free(certificate);
        }
    }

    close(store, 0);
    return good;
}

typedef struct {
    BOOL (WINAPI *write)(PCREDENTIALW, DWORD);
    BOOL (WINAPI *read)(LPCWSTR, DWORD, DWORD, PCREDENTIALW *);
    BOOL (WINAPI *remove)(LPCWSTR, DWORD, DWORD);
    BOOL (WINAPI *enumerate)(LPCWSTR, DWORD, DWORD *, PCREDENTIALW **);
    VOID (WINAPI *free)(PVOID);
} CredentialCalls;

// Credential Manager, asked by several threads or processes at once, loses
// some of what it said it did: a credential deleted is there again, one written
// is not found. So the calls of the session's Sable programs go one at a time,
// by a mutex of a name. One that cannot be had (another user's in the session,
// or held for 5 seconds by a program that is stopped) is done without: NULL.
static HANDLE keystore_enter(void) {
    HANDLE turn = CreateMutexW(NULL, FALSE, L"Local\\sable.keystore");
    if (turn != NULL) {
        DWORD result = WaitForSingleObject(turn, 5000);
        if (result != WAIT_OBJECT_0 && result != WAIT_ABANDONED) {
            CloseHandle(turn);
            turn = NULL;
        }
    }

    return turn;
}

static void keystore_leave(HANDLE turn) {
    if (turn != NULL) {
        ReleaseMutex(turn);
        CloseHandle(turn);
    }
}

static bool keystore_credentials(CredentialCalls *calls) {
    HMODULE library = LoadLibraryExW(L"advapi32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (library == NULL) {
        return false;
    }

    *(FARPROC *)&calls->write = GetProcAddress(library, "CredWriteW");
    *(FARPROC *)&calls->read = GetProcAddress(library, "CredReadW");
    *(FARPROC *)&calls->remove = GetProcAddress(library, "CredDeleteW");
    *(FARPROC *)&calls->enumerate = GetProcAddress(library, "CredEnumerateW");
    *(FARPROC *)&calls->free = GetProcAddress(library, "CredFree");
    return calls->write != NULL && calls->read != NULL && calls->remove != NULL && calls->enumerate != NULL && calls->free != NULL;
}

// The UTF-8 text as UTF-16, ended by a zero, in memory to free; NULL if it
// is not UTF-8.
static wchar_t *keystore_wide(const char *text, long length) {
    int count = length == 0 ? 0 : MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text, (int)length, NULL, 0);
    if (length != 0 && count == 0) {
        return NULL;
    }

    wchar_t *wide = malloc(((size_t)count + 1) * sizeof(wchar_t));
    if (wide == NULL) {
        return NULL;
    }

    if (count != 0) {
        MultiByteToWideChar(CP_UTF8, 0, text, (int)length, wide, count);
    }

    wide[count] = 0;
    return wide;
}

// A credential's name (keystore_joined).
static wchar_t *keystore_target(const char *service, long service_length, const char *account, long account_length) {
    char *joined = keystore_joined(service, service_length, account, account_length);
    wchar_t *wide = joined == NULL ? NULL : keystore_wide(joined, (long)strlen(joined));
    free(joined);
    return wide;
}

static void keystore_forget(const CredentialCalls *calls, PCREDENTIALW credential) {
    SecureZeroMemory(credential->CredentialBlob, credential->CredentialBlobSize);
    calls->free(credential);
}

static int64_t keystore_secret_save(const char *service, long service_length, const char *account, long account_length, const unsigned char *bytes, long length) {
    CredentialCalls calls;
    if (!keystore_credentials(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    wchar_t *target = keystore_target(service, service_length, account, account_length);
    wchar_t *user = keystore_wide(account, account_length);
    int64_t result = KEYSTORE_FAILED;
    if (target != NULL && user != NULL) {
        CREDENTIALW credential;
        memset(&credential, 0, sizeof credential);
        credential.Type = CRED_TYPE_GENERIC;
        credential.TargetName = target;
        credential.UserName = user;
        credential.CredentialBlobSize = (DWORD)length;
        credential.CredentialBlob = (LPBYTE)bytes;
        credential.Persist = CRED_PERSIST_LOCAL_MACHINE;
        HANDLE turn = keystore_enter();
        result = calls.write(&credential, 0) ? 0 : keystore_failure(GetLastError());
        keystore_leave(turn);
    }

    free(target);
    free(user);
    return result;
}

// The account's credential, for keystore_forget, and 0; or what there is
// instead. One whose user is another account is not it: 0.25.0 and before
// named them unescaped, where "Bob" and "bob" were one. Called between
// keystore_enter and keystore_leave.
static int64_t keystore_credential(const CredentialCalls *calls, const wchar_t *target, const char *account, long account_length, PCREDENTIALW *credential) {
    wchar_t *user = keystore_wide(account, account_length);
    if (target == NULL || user == NULL) {
        free(user);
        return KEYSTORE_FAILED;
    }

    int64_t result = 0;
    if (!calls->read(target, CRED_TYPE_GENERIC, 0, credential)) {
        DWORD error = GetLastError();
        result = error == ERROR_NOT_FOUND ? KEYSTORE_NOT_FOUND : keystore_failure(error);
    } else if (wcscmp((*credential)->UserName == NULL ? L"" : (*credential)->UserName, user) != 0) {
        keystore_forget(calls, *credential);
        result = KEYSTORE_NOT_FOUND;
    }

    free(user);
    return result;
}

static int64_t keystore_secret_load(const char *service, long service_length, const char *account, long account_length, unsigned char *buffer, int64_t capacity) {
    CredentialCalls calls;
    if (!keystore_credentials(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    wchar_t *target = keystore_target(service, service_length, account, account_length);
    PCREDENTIALW credential = NULL;
    HANDLE turn = keystore_enter();
    int64_t result = keystore_credential(&calls, target, account, account_length, &credential);
    keystore_leave(turn);
    free(target);
    if (result != 0) {
        return result;
    }

    int64_t length = (int64_t)credential->CredentialBlobSize;
    if (length <= capacity && length > 0) {
        memcpy(buffer, credential->CredentialBlob, (size_t)length);
    }

    keystore_forget(&calls, credential);
    return length;
}

static int64_t keystore_secret_delete(const char *service, long service_length, const char *account, long account_length) {
    CredentialCalls calls;
    if (!keystore_credentials(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    wchar_t *target = keystore_target(service, service_length, account, account_length);
    PCREDENTIALW credential = NULL;
    HANDLE turn = keystore_enter();
    int64_t result = keystore_credential(&calls, target, account, account_length, &credential);
    if (result == 0) {
        keystore_forget(&calls, credential);
        if (!calls.remove(target, CRED_TYPE_GENERIC, 0)) {
            DWORD error = GetLastError();
            result = error == ERROR_NOT_FOUND ? KEYSTORE_NOT_FOUND : keystore_failure(error);
        }
    }

    keystore_leave(turn);
    free(target);
    return result;
}

// Whether the credential is the one its user's secret is saved as.
static bool keystore_is_saved(const char *service, long service_length, const char *account, const CREDENTIALW *credential) {
    wchar_t *target = keystore_target(service, service_length, account, (long)strlen(account));
    bool same = target != NULL && _wcsicmp(target, credential->TargetName) == 0;
    free(target);
    return same;
}

static int64_t keystore_secret_accounts(const char *service, long service_length, KeystoreNames *names) {
    CredentialCalls calls;
    if (!keystore_credentials(&calls)) {
        return KEYSTORE_UNSUPPORTED;
    }

    // Those that start with the service and the slash, and no others: what
    // the names are made of has no '*' of its own.
    wchar_t *start = keystore_target(service, service_length, "", 0);
    size_t length = start == NULL ? 0 : wcslen(start);
    wchar_t *filter = start == NULL ? NULL : malloc((length + 2) * sizeof(wchar_t));
    if (filter == NULL) {
        free(start);
        return KEYSTORE_FAILED;
    }

    memcpy(filter, start, length * sizeof(wchar_t));
    filter[length] = L'*';
    filter[length + 1] = 0;
    free(start);

    DWORD count = 0;
    PCREDENTIALW *credentials = NULL;
    HANDLE turn = keystore_enter();
    BOOL found = calls.enumerate(filter, 0, &count, &credentials);
    DWORD error = GetLastError();
    keystore_leave(turn);
    free(filter);
    if (!found) {
        return error == ERROR_NOT_FOUND ? 0 : keystore_failure(error);
    }

    int64_t result = 0;
    for (DWORD i = 0; i < count; i++) {
        CREDENTIALW *credential = credentials[i];
        SecureZeroMemory(credential->CredentialBlob, credential->CredentialBlobSize);
        if (credential->Type != CRED_TYPE_GENERIC || result != 0) {
            continue;
        }

        const wchar_t *user = credential->UserName == NULL ? L"" : credential->UserName;
        int room = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, user, -1, NULL, 0, NULL, NULL);
        if (room == 0) {
            // Another program's, which is not text.
            continue;
        }

        char *name = malloc((size_t)room);
        if (name == NULL) {
            result = KEYSTORE_FAILED;
            continue;
        }

        WideCharToMultiByte(CP_UTF8, 0, user, -1, name, room, NULL, NULL);
        if (keystore_is_saved(service, service_length, name, credential)) {
            keystore_name(names, name, (size_t)room - 1);
        }

        free(name);
    }

    calls.free(credentials);
    return result;
}

#elif defined(__linux__) && !defined(__ANDROID__)

#include <errno.h>
#include <sys/syscall.h>

// The kernel's keyring of the user (KEY_SPEC_USER_KEYRING), which keeps
// what it is given while the user has a session, and the keyctl operations
// asked of it.
#define KEYSTORE_RING (-4)
#define KEYSTORE_PROCESS_RING (-2)
#define KEYSTORE_DESCRIBE 6
#define KEYSTORE_LINK 8
#define KEYSTORE_SEARCH 10
#define KEYSTORE_READ 11
#define KEYSTORE_UNLINK 9

static bool keystore_certificates(void *block, int which) {
    (void)block;
    (void)which;
    return false;
}

static int64_t keystore_unsupported(int error) {
    // A system without keys, or a sandbox (seccomp) that refuses them.
    return error == ENOSYS || error == EPERM || error == EACCES ? KEYSTORE_UNSUPPORTED : keystore_failure((uint32_t)error);
}

static long keystore_find(const char *description) {
    return syscall(SYS_keyctl, KEYSTORE_SEARCH, KEYSTORE_RING, "user", description, 0);
}

static int64_t keystore_secret_save(const char *service, long service_length, const char *account, long account_length, const unsigned char *bytes, long length) {
    char *description = keystore_joined(service, service_length, account, account_length);
    if (description == NULL) {
        return KEYSTORE_FAILED;
    }

    // A key of the same description is updated in place.
    long key = syscall(SYS_add_key, "user", description, bytes, (size_t)length, KEYSTORE_RING);
    int error = errno;
    free(description);
    return key >= 0 ? 0 : keystore_unsupported(error);
}

static int64_t keystore_secret_load(const char *service, long service_length, const char *account, long account_length, unsigned char *buffer, int64_t capacity) {
    char *description = keystore_joined(service, service_length, account, account_length);
    if (description == NULL) {
        return KEYSTORE_FAILED;
    }

    long key = keystore_find(description);
    int error = errno;
    free(description);
    if (key < 0) {
        return error == ENOKEY || error == EKEYEXPIRED || error == EKEYREVOKED ? KEYSTORE_NOT_FOUND : keystore_unsupported(error);
    }

    // A key is read by whoever possesses it: a process that reaches it from
    // its own keyrings. Where the session's keyring does not link the user's
    // (a service, a CI runner, a container), nothing does; the process's
    // keyring, its own and gone with it, links the user's so that it does.
    syscall(SYS_keyctl, KEYSTORE_LINK, KEYSTORE_RING, KEYSTORE_PROCESS_RING);
    long length = syscall(SYS_keyctl, KEYSTORE_READ, key, buffer, (size_t)capacity);
    return length >= 0 ? (int64_t)length : keystore_failure((uint32_t)errno);
}

static int64_t keystore_secret_delete(const char *service, long service_length, const char *account, long account_length) {
    char *description = keystore_joined(service, service_length, account, account_length);
    if (description == NULL) {
        return KEYSTORE_FAILED;
    }

    long key = keystore_find(description);
    int error = errno;
    free(description);
    if (key < 0) {
        return error == ENOKEY || error == EKEYEXPIRED || error == EKEYREVOKED ? KEYSTORE_NOT_FOUND : keystore_unsupported(error);
    }

    return syscall(SYS_keyctl, KEYSTORE_UNLINK, key, KEYSTORE_RING) == 0 ? 0 : keystore_failure((uint32_t)errno);
}

// What a keyctl operation gives of a key (KEYSTORE_READ, KEYSTORE_DESCRIBE),
// in memory to free; NULL, errno saying why, where it gives nothing.
static char *keystore_ask(int operation, long key, long *length) {
    long room = 256;
    for (;;) {
        char *bytes = malloc((size_t)room);
        if (bytes == NULL) {
            errno = ENOMEM;
            return NULL;
        }

        *length = syscall(SYS_keyctl, operation, key, bytes, (size_t)room);
        if (*length >= 0 && *length <= room) {
            return bytes;
        }

        int error = errno;
        free(bytes);
        if (*length < 0) {
            errno = error;
            return NULL;
        }

        room = *length;
    }
}

// keystore_joined undone, in place, of one of its two parts: its length, or
// -1 for what it does not give, which no secret is found by.
static long keystore_unescape(char *name) {
    char *to = name;
    for (const char *from = name; *from != 0; from++) {
        if (keystore_is_plain((unsigned char)*from)) {
            *to++ = *from;
            continue;
        }

        if (*from != '%') {
            return -1;
        }

        int byte = 0;
        for (int i = 1; i <= 2; i++) {
            const char *digit = from[i] == 0 ? NULL : strchr("0123456789abcdef", from[i]);
            if (digit == NULL) {
                return -1;
            }

            byte = byte * 16 + (int)(digit - "0123456789abcdef");
        }

        if (byte == 0 || keystore_is_plain((unsigned char)byte)) {
            return -1;
        }

        *to++ = (char)byte;
        from += 2;
    }

    *to = 0;
    return (long)(to - name);
}

static int64_t keystore_secret_accounts(const char *service, long service_length, KeystoreNames *names) {
    long length;
    char *keys = keystore_ask(KEYSTORE_READ, KEYSTORE_RING, &length);
    if (keys == NULL) {
        return keystore_unsupported(errno);
    }

    char *start = keystore_joined(service, service_length, "", 0);
    if (start == NULL) {
        free(keys);
        return KEYSTORE_FAILED;
    }

    for (long i = 0; i + (long)sizeof(int32_t) <= length; i += (long)sizeof(int32_t)) {
        int32_t key;
        memcpy(&key, keys + i, sizeof key);
        long described;
        char *text = keystore_ask(KEYSTORE_DESCRIBE, key, &described);
        if (text == NULL) {
            // Gone meanwhile, or no key of ours: one this user may not see.
            continue;
        }

        // "user;uid;gid;permissions;description", of which the last may have
        // semicolons too.
        char *name = strncmp(text, "user;", 5) == 0 ? text : NULL;
        for (int skipped = 0; skipped < 4 && name != NULL; skipped++) {
            name = strchr(name, ';');
            name = name == NULL ? NULL : name + 1;
        }

        if (name != NULL && strncmp(name, start, strlen(start)) == 0) {
            char *account = name + strlen(start);
            long count = keystore_unescape(account);
            if (count >= 0) {
                keystore_name(names, account, (size_t)count);
            }
        }

        free(text);
    }

    free(start);
    free(keys);
    return 0;
}

// The user's message bus (D-Bus), through which Sable.Crypto asks the
// desktop's Secret Service (SessionBus.sb, which has the protocol): a Unix
// socket that is waited on with a limit, as SecretStore's calls are not
// async. Linux's alone.
#include <limits.h>
#include <poll.h>
#include <sys/auxv.h>
#include <sys/socket.h>
#include <sys/un.h>

// Who the bus is told this is; -1 for a program run with another's rights
// (set-user-ID), whose environment is not to say what it connects to.
int64_t sable_bus_user(void) {
    return getauxval(AT_SECURE) != 0 ? -1 : (int64_t)geteuid();
}

// A descriptor connected to the socket of the path, or of the abstract name;
// -1 for none there, -2 for one that has as many waiting for it as it takes.
int64_t sable_bus_connect(int64_t name, int64_t length, bool abstract) {
    struct sockaddr_un address = { .sun_family = AF_UNIX };
    size_t start = abstract ? 1 : 0;
    if (length <= 0 || (size_t)length + 1 > sizeof address.sun_path) {
        return -1;
    }

    memcpy(address.sun_path + start, (const char *)(intptr_t)name, (size_t)length);
    int bus = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    socklen_t size = (socklen_t)(offsetof(struct sockaddr_un, sun_path) + (size_t)length + 1);
    if (bus >= 0 && connect(bus, (const struct sockaddr *)&address, size) != 0) {
        bool busy = errno == EAGAIN;
        close(bus);
        return busy ? -2 : -1;
    }

    return bus;
}

// How many bytes were sent, or received (at least one; 0 for the end), within
// so many milliseconds; -1 where it failed, -2 where the time was up.
int64_t sable_bus_transfer(int64_t bus, int64_t bytes, int64_t count, bool sends, int64_t milliseconds) {
    struct pollfd ready = { .fd = (int)bus, .events = sends ? POLLOUT : POLLIN };
    void *at = (void *)(intptr_t)bytes;
    for (;;) {
        ssize_t moved = sends ? send((int)bus, at, (size_t)count, MSG_NOSIGNAL) : recv((int)bus, at, (size_t)count, 0);
        if (moved >= 0) {
            return moved;
        }

        if (errno == EINTR) {
            continue;
        }

        if (errno != EAGAIN && errno != EWOULDBLOCK) {
            return -1;
        }

        int64_t limit = milliseconds < 0 ? 0 : milliseconds;
        int found = poll(&ready, 1, limit > INT_MAX ? INT_MAX : (int)limit);
        if (found == 0) {
            return -2;
        }

        // Interrupted: the caller asks again, with the time that is left.
        if (found < 0) {
            return errno == EINTR ? -3 : -1;
        }
    }
}

void sable_bus_close(int64_t bus) {
    close((int)bus);
}

#else

static bool keystore_certificates(void *block, int which) {
    (void)block;
    (void)which;
    return false;
}

static int64_t keystore_secret_save(const char *service, long service_length, const char *account, long account_length, const unsigned char *bytes, long length) {
    (void)service, (void)service_length, (void)account, (void)account_length, (void)bytes, (void)length;
    return KEYSTORE_UNSUPPORTED;
}

static int64_t keystore_secret_load(const char *service, long service_length, const char *account, long account_length, unsigned char *buffer, int64_t capacity) {
    (void)service, (void)service_length, (void)account, (void)account_length, (void)buffer, (void)capacity;
    return KEYSTORE_UNSUPPORTED;
}

static int64_t keystore_secret_delete(const char *service, long service_length, const char *account, long account_length) {
    (void)service, (void)service_length, (void)account, (void)account_length;
    return KEYSTORE_UNSUPPORTED;
}

static int64_t keystore_secret_accounts(const char *service, long service_length, KeystoreNames *names) {
    (void)service, (void)service_length, (void)names;
    return KEYSTORE_UNSUPPORTED;
}

#endif

// The certificates of a store, as trust.c gives them (every one marked
// trusted), to be freed with sable_trust_free; 0 where the system has no
// such store.
int64_t sable_keystore_certificates(int64_t which) {
#if (defined(__APPLE__) && TARGET_OS_OSX) || defined(_WIN32)
    TrustBlock block = {NULL, sizeof(uint64_t), 0};
    if (!keystore_certificates(&block, (int)which) || block.bytes == NULL) {
        free(block.bytes);
        return 0;
    }

    uint64_t count = block.count - sizeof count;
    memcpy(block.bytes, &count, sizeof count);
    return (int64_t)(intptr_t)block.bytes;
#else
    (void)keystore_certificates(NULL, (int)which);
    return 0;
#endif
}

// 0, or KEYSTORE_UNSUPPORTED or a failure (keystore_failure).
int64_t sable_keystore_save(int64_t service, int64_t service_length, int64_t account, int64_t account_length, int64_t bytes, int64_t length) {
    return keystore_secret_save((const char *)(intptr_t)service, (long)service_length, (const char *)(intptr_t)account, (long)account_length,
                                (const unsigned char *)(intptr_t)bytes, (long)length);
}

// The secret's length, its bytes written if it is no more than the
// capacity; or KEYSTORE_NOT_FOUND, KEYSTORE_UNSUPPORTED or a failure.
int64_t sable_keystore_load(int64_t service, int64_t service_length, int64_t account, int64_t account_length, int64_t buffer, int64_t capacity) {
    return keystore_secret_load((const char *)(intptr_t)service, (long)service_length, (const char *)(intptr_t)account, (long)account_length,
                                (unsigned char *)(intptr_t)buffer, capacity);
}

// 0, or KEYSTORE_NOT_FOUND, KEYSTORE_UNSUPPORTED or a failure.
int64_t sable_keystore_delete(int64_t service, int64_t service_length, int64_t account, int64_t account_length) {
    return keystore_secret_delete((const char *)(intptr_t)service, (long)service_length, (const char *)(intptr_t)account, (long)account_length);
}

// The accounts that have a secret of the service's, each ended by a zero and
// in no order: how many bytes that is, written as far as each fits; or
// KEYSTORE_UNSUPPORTED or a failure.
int64_t sable_keystore_accounts(int64_t service, int64_t service_length, int64_t buffer, int64_t capacity) {
    KeystoreNames names = {(char *)(intptr_t)buffer, capacity, 0};
    int64_t result = keystore_secret_accounts((const char *)(intptr_t)service, (long)service_length, &names);
    return result < 0 ? result : names.length;
}

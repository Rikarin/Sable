// The system's trusted certificates, for Sable.Crypto.X509's TrustStore: on
// macOS the Security framework's anchors and the users' and the
// administrator's settings, on Windows the ROOT and Disallowed stores. The
// libraries are loaded only here, so that a program that does not ask links
// with neither. Elsewhere there are none, and the library reads the system's
// files.
//
// They are given as one block: how many bytes follow, as a uint64_t, and for
// each certificate a byte, how many bytes it has, as a uint32_t, and those, in
// DER. The byte is 1 for one that is trusted, 0 for one that must not be, and
// for one of which the library decides, by what the system says of it that
// follows, 2 on Windows and 3 on macOS. What follows are runs of bytes, each
// after its count, as a uint32_t (TRUST_ABSENT for one that is not there):
//   2: four, as the certificate's properties of those names have them: since
//      when it is distrusted, for what it is, the last time of issue that
//      counts, and for what (WindowsRootProperties.sb);
//   3: one, of two bytes for each of the certificate's trust settings: TRUST_
//      flags, and the setting's result (MacTrustSetting.sb).

typedef struct {
    unsigned char *bytes;
    size_t count;
    size_t capacity;
} TrustBlock;

#if (defined(__APPLE__) && TARGET_OS_OSX) || defined(_WIN32)

#define TRUST_ABSENT UINT32_MAX

// The most bytes a certificate has, or what follows one.
#define TRUST_MOST ((size_t)1 << 20)

static bool trust_put(TrustBlock *block, const void *bytes, size_t length) {
    size_t wanted = block->count + length;
    if (wanted > block->capacity) {
        size_t capacity = block->capacity < 1 << 16 ? 1 << 17 : block->capacity * 2;
        while (capacity < wanted) {
            capacity *= 2;
        }

        unsigned char *grown = realloc(block->bytes, capacity);
        if (grown == NULL) {
            return false;
        }

        block->bytes = grown;
        block->capacity = capacity;
    }

    if (length > 0) {
        memcpy(block->bytes + block->count, bytes, length);
    }

    block->count = wanted;
    return true;
}

// A run of bytes after its count; NULL is one that is not there.
static bool trust_put_run(TrustBlock *block, const void *bytes, size_t length) {
    uint32_t size = bytes == NULL ? TRUST_ABSENT : (uint32_t)length;
    return trust_put(block, &size, sizeof size) && (bytes == NULL || trust_put(block, bytes, length));
}

static bool trust_append(TrustBlock *block, bool trusted, const void *der, size_t length) {
    unsigned char kind = trusted ? 1 : 0;
    return length > TRUST_MOST || (trust_put(block, &kind, 1) && trust_put_run(block, der, length));
}

#endif

#if defined(__APPLE__)

#include <TargetConditionals.h>

#if TARGET_OS_OSX

#include <dlfcn.h>

typedef const void *TrustRef;

// What is called of the two frameworks.
typedef struct {
    void (*release)(TrustRef);
    long (*array_count)(TrustRef);
    TrustRef (*array_at)(TrustRef, long);
    TrustRef (*dictionary_value)(TrustRef, TrustRef);
    long (*data_length)(TrustRef);
    const unsigned char *(*data_bytes)(TrustRef);
    unsigned char (*number_value)(TrustRef, long, void *);
    unsigned char (*equal)(TrustRef, TrustRef);
    TrustRef (*string)(TrustRef, const char *, uint32_t);
    int (*anchors)(TrustRef *);
    int (*settings_certificates)(uint32_t, TrustRef *);
    int (*settings)(TrustRef, uint32_t, TrustRef *);
    TrustRef (*certificate_data)(TrustRef);
    TrustRef (*policy_properties)(TrustRef);
    TrustRef result_key, policy_key, policy_oid_key, ssl_oid;
    // The keys that have a setting hold for some uses only.
    TrustRef limits[4];
} TrustCalls;

// What is said of a trust setting.
enum { TRUST_OTHER_POLICY = 1, TRUST_LIMITED = 2 };

static bool trust_calls(TrustCalls *calls) {
    void *cf = dlopen("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", RTLD_LAZY | RTLD_LOCAL);
    void *security = dlopen("/System/Library/Frameworks/Security.framework/Security", RTLD_LAZY | RTLD_LOCAL);
    if (cf == NULL || security == NULL) {
        return false;
    }

    struct { void **function; void *library; const char *name; } wanted[] = {
        {(void **)&calls->release, cf, "CFRelease"},
        {(void **)&calls->array_count, cf, "CFArrayGetCount"},
        {(void **)&calls->array_at, cf, "CFArrayGetValueAtIndex"},
        {(void **)&calls->dictionary_value, cf, "CFDictionaryGetValue"},
        {(void **)&calls->data_length, cf, "CFDataGetLength"},
        {(void **)&calls->data_bytes, cf, "CFDataGetBytePtr"},
        {(void **)&calls->number_value, cf, "CFNumberGetValue"},
        {(void **)&calls->equal, cf, "CFEqual"},
        {(void **)&calls->string, cf, "CFStringCreateWithCString"},
        {(void **)&calls->anchors, security, "SecTrustCopyAnchorCertificates"},
        {(void **)&calls->settings_certificates, security, "SecTrustSettingsCopyCertificates"},
        {(void **)&calls->settings, security, "SecTrustSettingsCopyTrustSettings"},
        {(void **)&calls->certificate_data, security, "SecCertificateCopyData"},
        {(void **)&calls->policy_properties, security, "SecPolicyCopyProperties"},
    };
    for (size_t i = 0; i < sizeof wanted / sizeof wanted[0]; i++) {
        *wanted[i].function = dlsym(wanted[i].library, wanted[i].name);
        if (*wanted[i].function == NULL) {
            return false;
        }
    }

    // Constants of the headers, but for two whose strings are theirs.
    const uint32_t utf8 = 0x08000100;
    calls->result_key = calls->string(NULL, "kSecTrustSettingsResult", utf8);
    calls->policy_key = calls->string(NULL, "kSecTrustSettingsPolicy", utf8);
    calls->policy_oid_key = calls->string(NULL, "SecPolicyOid", utf8);
    calls->ssl_oid = calls->string(NULL, "1.2.840.113635.100.1.3", utf8);
    // One host, one application, some uses of the key, in spite of one error.
    calls->limits[0] = calls->string(NULL, "kSecTrustSettingsPolicyString", utf8);
    calls->limits[1] = calls->string(NULL, "kSecTrustSettingsApplication", utf8);
    calls->limits[2] = calls->string(NULL, "kSecTrustSettingsKeyUsage", utf8);
    calls->limits[3] = calls->string(NULL, "kSecTrustSettingsAllowedError", utf8);
    for (int i = 0; i < 4; i++) {
        if (calls->limits[i] == NULL) {
            return false;
        }
    }

    return calls->result_key != NULL && calls->policy_key != NULL && calls->policy_oid_key != NULL && calls->ssl_oid != NULL;
}

// Added with its settings of a domain, for the library to decide by; a
// certificate that has none there is left out.
static bool trust_add_settings(const TrustCalls *calls, TrustBlock *block, TrustRef certificate, uint32_t domain) {
    TrustRef settings = NULL;
    if (calls->settings(certificate, domain, &settings) != 0 || settings == NULL) {
        return true;
    }

    long count = calls->array_count(settings);
    TrustRef data = calls->certificate_data(certificate);
    unsigned char *entries = malloc(count > 0 ? (size_t)count * 2 : 1);
    if (data == NULL || entries == NULL || (size_t)calls->data_length(data) > TRUST_MOST) {
        bool left_out = entries != NULL;
        free(entries);
        if (data != NULL) {
            calls->release(data);
        }

        calls->release(settings);
        return left_out;
    }

    for (long i = 0; i < count; i++) {
        TrustRef entry = calls->array_at(settings, i);
        unsigned char flags = 0;
        TrustRef policy = calls->dictionary_value(entry, calls->policy_key);
        if (policy != NULL) {
            TrustRef properties = calls->policy_properties(policy);
            TrustRef oid = properties == NULL ? NULL : calls->dictionary_value(properties, calls->policy_oid_key);
            if (oid == NULL || calls->equal(oid, calls->ssl_oid) == 0) {
                flags |= TRUST_OTHER_POLICY;
            }

            if (properties != NULL) {
                calls->release(properties);
            }
        }

        for (int limit = 0; limit < 4; limit++) {
            if (calls->dictionary_value(entry, calls->limits[limit]) != NULL) {
                flags |= TRUST_LIMITED;
            }
        }

        // kSecTrustSettingsResultTrustRoot, where it does not say; a
        // kCFNumberSInt32Type.
        int32_t result = 1;
        TrustRef number = calls->dictionary_value(entry, calls->result_key);
        if (number != NULL) {
            calls->number_value(number, 3, &result);
        }

        entries[2 * i] = flags;
        entries[2 * i + 1] = result >= 0 && result < 256 ? (unsigned char)result : 0;
    }

    const unsigned char kind = 3;
    bool added = trust_put(block, &kind, 1) && trust_put_run(block, calls->data_bytes(data), (size_t)calls->data_length(data))
                 && trust_put_run(block, entries, (size_t)count * 2);
    free(entries);
    calls->release(data);
    calls->release(settings);
    return added;
}

static bool trust_add_anchor(const TrustCalls *calls, TrustBlock *block, TrustRef certificate) {
    TrustRef data = calls->certificate_data(certificate);
    if (data == NULL) {
        return true;
    }

    bool added = trust_append(block, true, calls->data_bytes(data), (size_t)calls->data_length(data));
    calls->release(data);
    return added;
}

static bool trust_load(TrustBlock *block) {
    TrustCalls calls;
    if (!trust_calls(&calls)) {
        return false;
    }

    bool good = true;
    TrustRef all = NULL;
    if (calls.anchors(&all) == 0 && all != NULL) {
        long count = calls.array_count(all);
        for (long i = 0; i < count && good; i++) {
            good = trust_add_anchor(&calls, block, calls.array_at(all, i));
        }

        calls.release(all);
    }

    // kSecTrustSettingsDomainUser and kSecTrustSettingsDomainAdmin.
    for (uint32_t domain = 0; domain < 2 && good; domain++) {
        all = NULL;
        if (calls.settings_certificates(domain, &all) != 0 || all == NULL) {
            continue;
        }

        long count = calls.array_count(all);
        for (long i = 0; i < count && good; i++) {
            good = trust_add_settings(&calls, block, calls.array_at(all, i), domain);
        }

        calls.release(all);
    }

    calls.release(calls.result_key);
    calls.release(calls.policy_key);
    calls.release(calls.policy_oid_key);
    calls.release(calls.ssl_oid);
    for (int i = 0; i < 4; i++) {
        calls.release(calls.limits[i]);
    }

    return good;
}

#else

static bool trust_load(TrustBlock *block) {
    (void)block;
    return false;
}

#endif

#elif defined(_WIN32)

#include <wincrypt.h>

typedef struct {
    HCERTSTORE (WINAPI *open)(HCRYPTPROV_LEGACY, LPCWSTR);
    PCCERT_CONTEXT (WINAPI *next)(HCERTSTORE, PCCERT_CONTEXT);
    BOOL (WINAPI *close)(HCERTSTORE, DWORD);
    BOOL (WINAPI *usage)(PCCERT_CONTEXT, DWORD, PCERT_ENHKEY_USAGE, DWORD *);
    BOOL (WINAPI *property)(PCCERT_CONTEXT, DWORD, void *, DWORD *);
} TrustCalls;

// Whether the certificate is for TLS servers: for everything, unless it, or
// the administrator, lists what it is for.
static bool trust_serves(const TrustCalls *calls, PCCERT_CONTEXT certificate) {
    union {
        CERT_ENHKEY_USAGE usage;
        unsigned char bytes[4096];
    } found;
    DWORD size = sizeof found;
    if (!calls->usage(certificate, 0, &found.usage, &size)) {
        return GetLastError() == (DWORD)CRYPT_E_NOT_FOUND;
    }

    if (found.usage.cUsageIdentifier == 0) {
        return GetLastError() == (DWORD)CRYPT_E_NOT_FOUND;
    }

    for (DWORD i = 0; i < found.usage.cUsageIdentifier; i++) {
        if (strcmp(found.usage.rgpszUsageIdentifier[i], "1.3.6.1.5.5.7.3.1") == 0 || strcmp(found.usage.rgpszUsageIdentifier[i], "2.5.29.37.0") == 0) {
            return true;
        }
    }

    return false;
}

// Added with what Windows keeps with it: CERT_DISALLOWED_FILETIME_PROP_ID,
// CERT_DISALLOWED_ENHKEY_USAGE_PROP_ID, CERT_NOT_BEFORE_FILETIME_PROP_ID and
// CERT_NOT_BEFORE_ENHKEY_USAGE_PROP_ID, by number, as older headers have not
// all of them.
static bool trust_add_root(const TrustCalls *calls, TrustBlock *block, PCCERT_CONTEXT certificate) {
    static const DWORD properties[] = {104, 122, 126, 127};
    if (certificate->cbCertEncoded > TRUST_MOST) {
        return true;
    }

    const unsigned char kind = 2;
    if (!trust_put(block, &kind, 1) || !trust_put_run(block, certificate->pbCertEncoded, certificate->cbCertEncoded)) {
        return false;
    }

    for (int i = 0; i < 4; i++) {
        // One that is there and is longer than any is, or cannot be read, is
        // given as a zero, which is none and the library takes for the
        // strictest. (One of no bytes says nothing.)
        unsigned char value[4096] = {0};
        DWORD size = sizeof value;
        bool read = calls->property(certificate, properties[i], value, &size) != FALSE;
        bool absent = !read && GetLastError() == (DWORD)CRYPT_E_NOT_FOUND;
        if (!trust_put_run(block, absent ? NULL : value, read ? size : 1)) {
            return false;
        }
    }

    return true;
}

static bool trust_load(TrustBlock *block) {
    HMODULE library = LoadLibraryExW(L"crypt32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (library == NULL) {
        return false;
    }

    TrustCalls calls;
    *(FARPROC *)&calls.open = GetProcAddress(library, "CertOpenSystemStoreW");
    *(FARPROC *)&calls.next = GetProcAddress(library, "CertEnumCertificatesInStore");
    *(FARPROC *)&calls.close = GetProcAddress(library, "CertCloseStore");
    *(FARPROC *)&calls.usage = GetProcAddress(library, "CertGetEnhancedKeyUsage");
    *(FARPROC *)&calls.property = GetProcAddress(library, "CertGetCertificateContextProperty");
    if (calls.open == NULL || calls.next == NULL || calls.close == NULL || calls.usage == NULL || calls.property == NULL) {
        return false;
    }

    bool good = true;
    for (int i = 0; i < 2 && good; i++) {
        HCERTSTORE store = calls.open(0, i == 0 ? L"ROOT" : L"Disallowed");
        if (store == NULL) {
            continue;
        }

        PCCERT_CONTEXT certificate = NULL;
        while ((certificate = calls.next(store, certificate)) != NULL) {
            if ((certificate->dwCertEncodingType & X509_ASN_ENCODING) != 0 && (i == 1 || trust_serves(&calls, certificate))) {
                // The last one is let go of by asking for the next.
                good = good && (i == 0 ? trust_add_root(&calls, block, certificate) : trust_append(block, false, certificate->pbCertEncoded, certificate->cbCertEncoded));
            }
        }

        calls.close(store, 0);
    }

    return good;
}

typedef struct {
    HCERTSTORE (WINAPI *open)(LPCSTR, DWORD, HCRYPTPROV_LEGACY, DWORD, const void *);
    BOOL (WINAPI *add)(HCERTSTORE, DWORD, const BYTE *, DWORD, DWORD, PCCERT_CONTEXT *);
    BOOL (WINAPI *chain)(HCERTCHAINENGINE, PCCERT_CONTEXT, LPFILETIME, HCERTSTORE, PCERT_CHAIN_PARA, DWORD, LPVOID, PCCERT_CHAIN_CONTEXT *);
    void (WINAPI *free_chain)(PCCERT_CHAIN_CONTEXT);
    BOOL (WINAPI *free_certificate)(PCCERT_CONTEXT);
} TrustChainCalls;

// Windows does not install every root it trusts: it fetches one the first
// time a program has it check a chain that ends there, which is asked for
// here. The certificates are a server's, its own first, each after its count
// as a uint32_t. What it answers is one root, as trust_load gives it, where
// Windows trusts what it ends the chain in; the rest of what it finds is not
// taken, as the library checks the path itself. The chain is checked for a
// server's certificate, now, without asking who issued it for more
// (CERT_CHAIN_DISABLE_AIA, which older headers have not).
static bool trust_ask(TrustBlock *block, const unsigned char *certificates, size_t length) {
    HMODULE library = LoadLibraryExW(L"crypt32.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (library == NULL) {
        return false;
    }

    TrustCalls calls = {0};
    TrustChainCalls chains;
    *(FARPROC *)&calls.close = GetProcAddress(library, "CertCloseStore");
    *(FARPROC *)&calls.usage = GetProcAddress(library, "CertGetEnhancedKeyUsage");
    *(FARPROC *)&calls.property = GetProcAddress(library, "CertGetCertificateContextProperty");
    *(FARPROC *)&chains.open = GetProcAddress(library, "CertOpenStore");
    *(FARPROC *)&chains.add = GetProcAddress(library, "CertAddEncodedCertificateToStore");
    *(FARPROC *)&chains.chain = GetProcAddress(library, "CertGetCertificateChain");
    *(FARPROC *)&chains.free_chain = GetProcAddress(library, "CertFreeCertificateChain");
    *(FARPROC *)&chains.free_certificate = GetProcAddress(library, "CertFreeCertificateContext");
    if (calls.close == NULL || calls.usage == NULL || calls.property == NULL || chains.open == NULL || chains.add == NULL || chains.chain == NULL
        || chains.free_chain == NULL || chains.free_certificate == NULL) {
        return false;
    }

    // CERT_STORE_PROV_MEMORY and CERT_STORE_ADD_ALWAYS: in no store of the
    // system's.
    HCERTSTORE store = chains.open((LPCSTR)2, 0, 0, 0, NULL);
    if (store == NULL) {
        return false;
    }

    PCCERT_CONTEXT first = NULL;
    size_t at = 0;
    while (length - at >= sizeof(uint32_t)) {
        uint32_t size;
        memcpy(&size, certificates + at, sizeof size);
        at += sizeof size;
        if (size > length - at) {
            break;
        }

        // One that Windows cannot read is left out, but the first.
        bool added = chains.add(store, X509_ASN_ENCODING, certificates + at, size, 4, first == NULL ? &first : NULL) != FALSE;
        if (!added && first == NULL) {
            break;
        }

        at += size;
    }

    bool good = false;
    if (first != NULL) {
        char server[] = "1.3.6.1.5.5.7.3.1";
        LPSTR usages[] = {server};
        CERT_CHAIN_PARA parameters;
        memset(&parameters, 0, sizeof parameters);
        parameters.cbSize = sizeof parameters;
        parameters.RequestedUsage.dwType = USAGE_MATCH_TYPE_AND;
        parameters.RequestedUsage.Usage.cUsageIdentifier = 1;
        parameters.RequestedUsage.Usage.rgpszUsageIdentifier = usages;
        PCCERT_CHAIN_CONTEXT found = NULL;
        if (chains.chain(NULL, first, NULL, store, &parameters, 0x00002000, NULL, &found) && found != NULL) {
            // CERT_TRUST_IS_UNTRUSTED_ROOT, CERT_TRUST_IS_PARTIAL_CHAIN and
            // CERT_TRUST_IS_EXPLICIT_DISTRUST.
            const DWORD untrusted = 0x00000020 | 0x00010000 | 0x04000000;
            if ((found->TrustStatus.dwErrorStatus & untrusted) == 0 && found->cChain > 0) {
                PCERT_SIMPLE_CHAIN chain = found->rgpChain[found->cChain - 1];
                if (chain->cElement > 0) {
                    PCCERT_CONTEXT root = chain->rgpElement[chain->cElement - 1]->pCertContext;
                    good = trust_serves(&calls, root) && trust_add_root(&calls, block, root);
                }
            }

            chains.free_chain(found);
        }

        chains.free_certificate(first);
    }

    calls.close(store, 0);
    return good;
}

#else

static bool trust_load(TrustBlock *block) {
    (void)block;
    return false;
}

#endif

static int64_t trust_give(TrustBlock block, bool good) {
    if (!good || block.bytes == NULL) {
        free(block.bytes);
        return 0;
    }

    uint64_t count = block.count - sizeof count;
    memcpy(block.bytes, &count, sizeof count);
    return (int64_t)(intptr_t)block.bytes;
}

// The block's address, to be freed with sable_trust_free, or 0 for none.
int64_t sable_trust_load(void) {
    TrustBlock block = {NULL, sizeof(uint64_t), 0};
    bool good = trust_load(&block);
    return trust_give(block, good);
}

#if defined(_WIN32)

// The root that Windows ends a server's chain in, a block as
// sable_trust_load's of one certificate, or 0 where it trusts none: it may
// ask Microsoft for it, and takes as long as that does.
int64_t sable_trust_ask(const uint8_t *certificates, int64_t length) {
    TrustBlock block = {NULL, sizeof(uint64_t), 0};
    bool good = trust_ask(&block, certificates, (size_t)length);
    return trust_give(block, good);
}

#endif

void sable_trust_free(int64_t address) {
    free((void *)(intptr_t)address);
}

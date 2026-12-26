/*
 * toh_mono - Mesa-safe launcher for PortMaster's mono-6.12.0.122 runtime.
 *
 * PortMaster's mono-sgen binary statically links LLVM 6.0 and exports 14,500+
 * global llvm::* symbols, which causes SIGSEGV when modern Mesa (24/25+) later
 * dlopens libLLVM.so.19+. By pre-loading Mesa EGL/GLES/DRI (RTLD_NOW|RTLD_LOCAL)
 * BEFORE libmonosgen-2.0.so.1 enters global scope, Mesa's libLLVM binds and
 * initializes 100% against its own symbols while libmono-native.so still gets
 * full access to all mono_* symbols.
 *
 * Usage: toh_mono <monodir> <assembly.exe> [args...]
 * Licensed under the MIT License.
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>

typedef int (*mono_main_fn)(int argc, char **argv);
typedef void (*mono_set_dirs_fn)(const char *assembly_dir, const char *config_dir);

static void preload_optional(const char *path, int flags) {
    (void)dlopen(path, flags);
}

int main(int argc, char **argv) {
    if (argc < 3) {
        fprintf(stderr, "Usage: %s <monodir> <assembly.exe> [args...]\n", argv[0]);
        return 2;
    }

    const char *monodir = argv[1];
    char libpath[1024], libdir[1024], etcdir[1024], binpath[1024];
    snprintf(libpath, sizeof(libpath), "%s/lib/libmonosgen-2.0.so.1", monodir);
    snprintf(libdir, sizeof(libdir), "%s/lib", monodir);
    snprintf(etcdir, sizeof(etcdir), "%s/etc", monodir);
    snprintf(binpath, sizeof(binpath), "%s/bin/mono", monodir);

    /*
     * 1. Pre-load system Mesa EGL/GLES/DRI (and thus Mesa's libLLVM) with
     *    RTLD_NOW | RTLD_LOCAL BEFORE Mono's static LLVM 6.0 symbols enter
     *    the process global scope.
     */
    const char *mesa_libs[] = {
        "libEGL.so.1",
        "libGLESv2.so.2",
        "libEGL_mesa.so.0",
        "libgbm.so.1",
        "/usr/lib/dri/libdril_dri.so",
        "/usr/lib/dri/panfrost_dri.so",
        "/usr/lib/dri/virtio_gpu_dri.so",
        "/usr/lib/aarch64-linux-gnu/dri/libdril_dri.so",
        "/usr/lib/aarch64-linux-gnu/dri/panfrost_dri.so",
        "/usr/lib/aarch64-linux-gnu/dri/virtio_gpu_dri.so",
        NULL
    };
    for (int i = 0; mesa_libs[i]; i++) {
        preload_optional(mesa_libs[i], RTLD_NOW | RTLD_LOCAL);
    }

    /* 2. Ensure C++ runtime symbols (e.g. __cxa_pure_virtual) are visible to libmonosgen */
    preload_optional("libstdc++.so.6", RTLD_NOW | RTLD_GLOBAL);

    /* 3. Load official PortMaster libmonosgen-2.0.so.1 globally so libmono-native works */
    void *h = dlopen(libpath, RTLD_LAZY | RTLD_GLOBAL);
    if (!h) {
        fprintf(stderr, "toh_mono: failed to dlopen %s: %s\n", libpath, dlerror());
        return 1;
    }

    mono_set_dirs_fn set_dirs = (mono_set_dirs_fn)dlsym(h, "mono_set_dirs");
    if (set_dirs) {
        set_dirs(libdir, etcdir);
    }

    mono_main_fn mono_main = (mono_main_fn)dlsym(h, "mono_main");
    if (!mono_main) {
        fprintf(stderr, "toh_mono: mono_main not found: %s\n", dlerror());
        return 1;
    }

    int m_argc = argc - 1;
    char **m_argv = (char **)calloc((size_t)m_argc + 1, sizeof(char *));
    if (!m_argv) return 1;
    m_argv[0] = binpath;
    for (int i = 2; i < argc; i++) {
        m_argv[i - 1] = argv[i];
    }

    int rc = mono_main(m_argc, m_argv);
    free(m_argv);
    return rc;
}

#pragma once

#if defined(__APPLE__)
    #define AZOTH_OS_APPLE 1
#else
    #define AZOTH_OS_APPLE 0
#endif

#if defined(__aarch64__)
    #define AZOTH_CPU_ARM 1
#else
    #define AZOTH_CPU_ARM 0
#endif

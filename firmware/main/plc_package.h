#ifndef PLC_PACKAGE_H
#define PLC_PACKAGE_H

#include <stddef.h>
#include <stdint.h>

typedef struct {
    const uint8_t *image;
    size_t image_length;
    const uint8_t *source;
    size_t source_length;
} plc_package_t;

// Both views refer to the original bytes. A legacy PLC1 image has no source view.
const char *plc_package_unpack(const uint8_t *bytes, size_t length, plc_package_t *package);

#endif

#include "plc_package.h"
#include "plc_vm.h"

#include <string.h>

enum { PACKAGE_HEADER_BYTES = 8, GZIP_MINIMUM_BYTES = 20 };

static uint32_t read_u32(const uint8_t bytes[4])
{
    return bytes[0] | ((uint32_t)bytes[1] << 8) | ((uint32_t)bytes[2] << 16) | ((uint32_t)bytes[3] << 24);
}

const char *plc_package_unpack(const uint8_t *bytes, size_t length, plc_package_t *package)
{
    if (!bytes || length < PLC_IMAGE_HEADER_BYTES || length > PLC_IMAGE_MAX_BYTES) {
        return "Invalid ESP32 program length.";
    }
    if (memcmp(bytes, "PLC1", 4) == 0) {
        *package = (plc_package_t){ .image = bytes, .image_length = length };
        return NULL;
    }
    if (memcmp(bytes, "PLCP", 4) != 0) return "Invalid ESP32 program header.";

    size_t image_length = read_u32(bytes + 4);
    if (image_length < PLC_IMAGE_HEADER_BYTES || image_length > length - PACKAGE_HEADER_BYTES ||
        memcmp(bytes + PACKAGE_HEADER_BYTES, "PLC1", 4) != 0) {
        return "Invalid program image in the ESP32 package.";
    }
    const uint8_t *source = bytes + PACKAGE_HEADER_BYTES + image_length;
    size_t source_length = length - PACKAGE_HEADER_BYTES - image_length;
    if (source_length < GZIP_MINIMUM_BYTES || source[0] != 0x1f || source[1] != 0x8b || source[2] != 8 ||
        (source[3] & 0xe0) != 0 || !read_u32(source + source_length - 4)) {
        return "Invalid compressed project document in the ESP32 package.";
    }
    *package = (plc_package_t){ .image = bytes + PACKAGE_HEADER_BYTES, .image_length = image_length,
        .source = source, .source_length = source_length };
    return NULL;
}

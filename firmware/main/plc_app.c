#include "plc_network.h"
#include "plc_package.h"

#include <inttypes.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "driver/gpio.h"
#include "driver/uart.h"
#include "esp_log.h"
#include "esp_rom_sys.h"
#include "esp_timer.h"
#include "freertos/FreeRTOS.h"
#include "freertos/semphr.h"
#include "freertos/task.h"
#include "nvs_flash.h"

#define SCAN_PERIOD_MS 20
#define PLC_PARTITION "plc_data"

static const char *const log_tag = "ladder-plc";
static plc_vm_t vm;
static SemaphoreHandle_t vm_mutex;
static bool storage_ready;

#ifdef PLC_EMBEDDED_PROJECT
extern const uint8_t seed_start[] asm("_binary_plc_seed_bin_start");
extern const uint8_t seed_end[] asm("_binary_plc_seed_bin_end");
#endif

static bool gpio_read(void *context, uint8_t pin, bool *level)
{
    (void)context;
    *level = gpio_get_level(pin) != 0;
    return true;
}

static bool gpio_write(void *context, uint8_t pin, bool level)
{
    (void)context;
    return gpio_set_level(pin, level) == ESP_OK;
}

static void gpio_shift_pause(void *context, uint8_t microseconds)
{
    (void)context;
    esp_rom_delay_us(microseconds);
}

static const plc_io_t gpio_io = { .read = gpio_read, .write = gpio_write, .shift_pause = gpio_shift_pause };

static gpio_pull_mode_t strapping_pull(uint8_t pin)
{
    switch (pin) {
    case PLC_SRI_LOAD_GPIO: case PLC_SRI_DATA_GPIO: return GPIO_PULLUP_ONLY;
    case PLC_SRI_CLOCK_GPIO: return GPIO_PULLDOWN_ONLY;
    default: return GPIO_FLOATING;
    }
}

static void release_pins(const plc_image_t *image)
{
    if (!image) return;
    // Disable each relay driver before releasing its data, clock or latch pins.
    for (size_t index = 0; index < image->shift_count; index++) {
        const uint8_t enable = image->shifts[index].enable;
        if (enable != UINT8_MAX) gpio_set_level(image->io[enable].pin, 1);
    }
    for (size_t index = 0; index < image->io_count; index++) {
        const plc_io_mapping_t *mapping = &image->io[index];
        const gpio_pull_mode_t pull = mapping->shift_signal == PLC_SHIFT_ENABLE ? GPIO_PULLUP_ONLY : strapping_pull(mapping->pin);
        gpio_set_pull_mode(mapping->pin, pull);
        gpio_set_direction(mapping->pin, GPIO_MODE_DISABLE);
    }
}

static esp_err_t configure_pin(const plc_io_mapping_t *mapping)
{
    const bool output = mapping->mode == PLC_IO_OUTPUT;
    if (output) {
        // Set the level before enabling the driver. Shift lines idle low and OE starts disabled.
        const bool level = mapping->shift_signal == PLC_SHIFT_NONE
            ? (mapping->stop == PLC_OUTPUT_ON) != mapping->active_low
            : mapping->shift_signal == PLC_SHIFT_ENABLE || mapping->shift_signal == PLC_SHIFT_INPUT_LOAD;
        esp_err_t err = gpio_set_level(mapping->pin, level);
        if (err != ESP_OK) return err;
    }
    // GPIO0 also connects to the BOOT button and automatic reset circuit.
    const gpio_mode_t output_mode = mapping->pin == PLC_SRI_LOAD_GPIO ? GPIO_MODE_OUTPUT_OD : GPIO_MODE_OUTPUT;
    const gpio_pull_mode_t strap = strapping_pull(mapping->pin);
    gpio_config_t config = {
        .pin_bit_mask = UINT64_C(1) << mapping->pin,
        .mode = output ? output_mode : GPIO_MODE_INPUT,
        .pull_up_en = mapping->pull == PLC_PULL_UP || strap == GPIO_PULLUP_ONLY ? GPIO_PULLUP_ENABLE : GPIO_PULLUP_DISABLE,
        .pull_down_en = mapping->pull == PLC_PULL_DOWN || strap == GPIO_PULLDOWN_ONLY ? GPIO_PULLDOWN_ENABLE : GPIO_PULLDOWN_DISABLE,
        .intr_type = GPIO_INTR_DISABLE
    };
    return gpio_config(&config);
}

static esp_err_t configure_pins(const plc_image_t *image)
{
    if (!image) return ESP_OK;
    for (size_t index = 0; index < image->shift_count; index++) {
        const uint8_t enable = image->shifts[index].enable;
        if (enable == UINT8_MAX) continue;
        esp_err_t err = configure_pin(&image->io[enable]);
        if (err != ESP_OK) return err;
    }
    for (size_t index = 0; index < image->io_count; index++) {
        const plc_io_mapping_t *mapping = &image->io[index];
        if (mapping->shift_signal == PLC_SHIFT_ENABLE) continue;
        esp_err_t err = configure_pin(mapping);
        if (err != ESP_OK) return err;
    }
    return ESP_OK;
}

static void lock_vm(void *context)
{
    (void)context;
    xSemaphoreTake(vm_mutex, portMAX_DELAY);
}

static void unlock_vm(void *context)
{
    (void)context;
    xSemaphoreGive(vm_mutex);
}

static uint64_t now_ms(void *context)
{
    (void)context;
    return (uint64_t)esp_timer_get_time() / 1000;
}

static const char *enqueue(void *context, const plc_write_t *writes, size_t count, int *failed_index)
{
    (void)context;
    return plc_vm_write_batch(&vm, writes, count, failed_index);
}

static esp_err_t persist(const uint8_t *data, size_t length)
{
    if (!storage_ready) return ESP_ERR_INVALID_STATE;
    nvs_handle_t handle;
    esp_err_t status = nvs_open_from_partition(PLC_PARTITION, "controller", NVS_READWRITE, &handle);
    if (status != ESP_OK) return status;
    status = nvs_set_blob(handle, "program", data, length);
    if (status == ESP_OK) status = nvs_commit(handle);
    nvs_close(handle);
    return status;
}

static const char *download_error(const uint8_t expected[16])
{
    static const uint8_t empty_revision[16];
    if (vm.mode != PLC_MODE_STOP) return "Stop the controller before downloading.";
    if (memcmp(expected, vm.image ? vm.image->revision : empty_revision, 16) != 0) {
        return "The loaded program changed. Refresh and retry.";
    }
    return NULL;
}

static const char *download(void *context, const uint8_t expected[16], const uint8_t *data, size_t length)
{
    (void)context;
    plc_package_t package;
    const char *error = plc_package_unpack(data, length, &package);
    if (error) return error;
    lock_vm(NULL);
    error = download_error(expected);
    unlock_vm(NULL);
    if (error) return error;

    // Decode outside the scan lock. Only the network task replaces the active program.
    plc_image_t *candidate = malloc(sizeof *candidate);
    if (!candidate) return "The controller has insufficient memory for a download.";
    error = plc_image_decode(candidate, package.image, package.image_length);
    if (error) {
        free(candidate);
        return error;
    }

    lock_vm(NULL);
    const plc_image_t *previous = vm.image;
    error = download_error(expected);
    if (!error) {
        release_pins(previous);
        if (configure_pins(candidate) != ESP_OK) error = "The board could not configure the requested pins.";
        else if (persist(data, length) != ESP_OK) error = "The controller could not save the program to flash.";
        if (!error) plc_vm_activate(&vm, candidate, &gpio_io);
        else {
            release_pins(candidate);
            if (configure_pins(previous) == ESP_OK) plc_vm_restore_outputs(&vm);
            else {
                release_pins(previous);
                ESP_LOGE(log_tag, "Could not restore the previous project's GPIO settings.");
            }
        }
    }
    unlock_vm(NULL);
    if (error) free(candidate);
    else free((void *)previous);
    return error;
}

static const char *upload(void *context, uint8_t *buffer, size_t capacity, const uint8_t **source, size_t *length)
{
    (void)context;
    // The network task owns program replacement, so the active image stays stable during this read.
    lock_vm(NULL);
    const plc_image_t *active = vm.image;
    unlock_vm(NULL);
    if (!active) return "No project is loaded on the controller.";

    static const char *const no_source = "The loaded program has no editable project document. Download it again with source included.";
    if (!storage_ready) return "The controller's program storage is unavailable.";
    nvs_handle_t handle;
    esp_err_t status = nvs_open_from_partition(PLC_PARTITION, "controller", NVS_READONLY, &handle);
    if (status == ESP_ERR_NVS_NOT_FOUND) return no_source;
    if (status != ESP_OK) return "The controller could not open the saved project.";
    size_t size = capacity < PLC_IMAGE_MAX_BYTES ? capacity : PLC_IMAGE_MAX_BYTES;
    status = nvs_get_blob(handle, "program", buffer, &size);
    nvs_close(handle);
    if (status == ESP_ERR_NVS_NOT_FOUND) return no_source;
    if (status == ESP_ERR_NVS_INVALID_LENGTH) return "The saved project exceeds the upload size limit.";
    if (status != ESP_OK) return "The controller could not read the saved project.";

    plc_package_t package;
    const char *error = plc_package_unpack(buffer, size, &package);
    if (error) return error;
    if (!package.source) return no_source;
    if (memcmp(package.image + 4, active->revision, sizeof active->revision) != 0 ||
        memcmp(package.image + 20, active->signature, sizeof active->signature) != 0) {
        return "The editable project document does not match the active program.";
    }
    *source = package.source;
    *length = package.source_length;
    return NULL;
}

static void boot_program(void)
{
    plc_image_t *image = malloc(sizeof *image);
    if (!image) {
        ESP_LOGE(log_tag, "Insufficient memory to load a project. Controller is in Stop.");
        return;
    }
    bool restored = false;
    nvs_handle_t handle;
    if (storage_ready && nvs_open_from_partition(PLC_PARTITION, "controller", NVS_READONLY, &handle) == ESP_OK) {
        size_t size = 0;
        if (nvs_get_blob(handle, "program", NULL, &size) == ESP_OK && size && size <= PLC_IMAGE_MAX_BYTES) {
            uint8_t *data = malloc(size);
            if (data) {
                plc_package_t package;
                if (nvs_get_blob(handle, "program", data, &size) == ESP_OK && !plc_package_unpack(data, size, &package))
                    restored = plc_image_decode(image, package.image, package.image_length) == NULL;
                free(data);
            }
        }
        nvs_close(handle);
        if (!restored) ESP_LOGW(log_tag, "Saved project could not be restored.");
    }
    if (!restored) {
#ifdef PLC_EMBEDDED_PROJECT
        const char *error = plc_image_decode(image, seed_start, seed_end - seed_start);
        if (error) {
            ESP_LOGE(log_tag, "Embedded project: %s", error);
            free(image);
            return;
        }
#else
        ESP_LOGI(log_tag, "No project loaded. Controller is in Stop.");
        free(image);
        return;
#endif
    }
    if (configure_pins(image) != ESP_OK) {
        release_pins(image);
        free(image);
        ESP_LOGE(log_tag, "Could not configure the project pins.");
    } else {
        plc_vm_activate(&vm, image, &gpio_io);
        ESP_LOGI(log_tag, "%s project loaded in Stop", restored ? "Saved" : "Embedded");
    }
}

static void scan_task(void *context)
{
    (void)context;
    TickType_t tick = xTaskGetTickCount();
    uint64_t previous_ms = now_ms(NULL);
    for (;;) {
        if (xTaskDelayUntil(&tick, pdMS_TO_TICKS(SCAN_PERIOD_MS)) == pdFALSE) tick = xTaskGetTickCount();
        lock_vm(NULL);
        int64_t scan_start_us = esp_timer_get_time();
        uint64_t current_ms = (uint64_t)scan_start_us / 1000;
        uint64_t elapsed = current_ms - previous_ms;
        previous_ms = current_ms;
        uint64_t scans_before = vm.scans;
        plc_vm_expire_buttons(&vm, current_ms);
        plc_vm_scan(&vm, elapsed > UINT32_MAX ? UINT32_MAX : (uint32_t)elapsed);
        if (vm.scans != scans_before) {
            plc_vm_publish_scan_time(&vm, (uint64_t)(esp_timer_get_time() - scan_start_us));
        }
        unlock_vm(NULL);
    }
}

// These GUIDs identify the four public tags in the included Supply Fan project.
static bool locate_fan_tag(uint8_t sample_id, plc_location_t *location)
{
    plc_tag_t tag = {0};
    tag.tag[3] = sample_id;
    return plc_vm_locate(&vm, &tag, location);
}

static void bench_status(void)
{
    static const uint8_t ids[] = {0x78, 0x79, 0x7a, 0x7b};
    static const char *const names[] = {"Fan_Request", "Input.Fan_Proven", "Output.Fan_Command", "Fan_Proof_Alarm"};
    int32_t values[sizeof(ids)] = {0};
    bool present[sizeof(ids)] = {0};
    lock_vm(NULL);
    uint8_t mode = vm.mode;
    uint64_t scans = vm.scans;
    const char *fault = vm.fault.message;
    for (size_t index = 0; index < sizeof(ids); index++) {
        plc_location_t location;
        if (locate_fan_tag(ids[index], &location))
            present[index] = plc_vm_read(&vm, location, &values[index]) != 0;
    }
    unlock_vm(NULL);
    printf("%s | scans %" PRIu64 "\n", mode == PLC_MODE_STOP ? "Stop" : mode == PLC_MODE_RUN ? "Run" : "Fault", scans);
    if (fault) printf("%s\n", fault);
    for (size_t index = 0; index < sizeof(ids); index++)
        if (present[index]) printf("%s = %" PRId32 "\n", names[index], values[index]);
}

static void bench_command(const char *line)
{
    if (!strcmp(line, "status")) { bench_status(); return; }
    if (!strcmp(line, "network")) { plc_network_print_status(); return; }
    if (!strcmp(line, "help")) {
        puts("Commands: status, network, run, stop, clear, request on, request off, help");
        return;
    }
    const char *error = NULL;
    lock_vm(NULL);
    if (!strcmp(line, "run")) {
        if (!plc_vm_run(&vm)) error = "Run requires a loaded project in Stop.";
    } else if (!strcmp(line, "stop")) plc_vm_stop(&vm);
    else if (!strcmp(line, "clear")) {
        if (!plc_vm_clear_fault(&vm)) error = "There is no active fault.";
    } else if (!strcmp(line, "request on") || !strcmp(line, "request off")) {
        plc_location_t request;
        if (!locate_fan_tag(0x78, &request)) error = "The loaded project has no Supply Fan request tag.";
        else {
            const plc_write_t write = { .destination = request, .type = PLC_TYPE_BOOL, .value = !strcmp(line, "request on") };
            int failed_index;
            error = plc_vm_write_batch(&vm, &write, 1, &failed_index);
        }
    } else error = "Unknown command. Type help.";
    unlock_vm(NULL);
    puts(error ? error : "OK");
}

static void console_task(void *context)
{
    (void)context;
    char line[48];
    size_t length = 0;
    bool overflow = false;
    puts("PLC USB console. Type help.");
    for (;;) {
        uint8_t c;
        if (uart_read_bytes(UART_NUM_0, &c, 1, portMAX_DELAY) != 1) continue;
        if (c == '\r' || c == '\n') {
            if (overflow) puts("Command too long.");
            else if (length) { line[length] = 0; bench_command(line); }
            length = 0;
            overflow = false;
        } else if (!overflow) {
            if (c == 8 || c == 127) { if (length) length--; }
            else if (c >= 32 && c <= 126) {
                if (length == sizeof(line) - 1) overflow = true;
                else line[length++] = (char)c;
            }
        }
    }
}

void app_main(void)
{
    vm_mutex = xSemaphoreCreateMutex();
    if (!vm_mutex) { ESP_LOGE(log_tag, "Could not create the controller lock."); return; }
    storage_ready = nvs_flash_init_partition(PLC_PARTITION) == ESP_OK;
    if (!storage_ready) ESP_LOGW(log_tag, "Program storage unavailable. Network downloads will be rejected.");
    boot_program();
    if (xTaskCreate(scan_task, "plc_scan", 4096, NULL, 8, NULL) != pdPASS) {
        ESP_LOGE(log_tag, "Could not start the scan task.");
        return;
    }
    static const plc_wire_host_t host = {
        .vm = &vm, .lock = lock_vm, .unlock = unlock_vm, .now_ms = now_ms,
        .download = download, .upload = upload, .enqueue = enqueue
    };
    plc_network_start(&host);
    if (uart_driver_install(UART_NUM_0, 512, 0, 0, NULL, 0) != ESP_OK ||
        xTaskCreate(console_task, "plc_console", 4096, NULL, 2, NULL) != pdPASS)
        ESP_LOGW(log_tag, "Could not start the bench console.");
}

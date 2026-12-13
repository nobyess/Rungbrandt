#include "plc_network.h"

#include <errno.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/time.h>
#include <unistd.h>

#include "esp_event.h"
#include "esp_log.h"
#include "esp_netif.h"
#include "esp_wifi.h"
#include "freertos/FreeRTOS.h"
#include "freertos/event_groups.h"
#include "freertos/task.h"
#include "lwip/sockets.h"
#include "nvs.h"
#include "nvs_flash.h"

#define PROVISION_PARTITION "plc_provision"
#define PROVISION_NAMESPACE "network"

static const char *const log_tag = "plc-network";
static const EventBits_t has_address = BIT0;
static const EventBits_t listener_ready = BIT1;
static EventGroupHandle_t wifi_state;
static esp_netif_t *station;
static uint16_t tcp_port = PLC_WIRE_PORT;

typedef struct {
    wifi_config_t wifi;
    esp_netif_ip_info_t ip;
    esp_netif_dns_info_t dns;
    bool use_static_ip;
    uint16_t port;
} network_settings_t;

static bool parse_port(const char *input, uint16_t *port)
{
    unsigned value = 0;
    const char *start = input;
    while (*input >= '0' && *input <= '9') {
        value = value * 10 + (unsigned)(*input++ - '0');
        if (value > UINT16_MAX) return false;
    }
    if (input == start || !value) return false;
    input += strspn(input, "\r\n");
    if (*input) return false;
    *port = (uint16_t)value;
    return true;
}

static bool valid_password(const char *password, size_t length)
{
    if (length < 8 || length > 64) return false;
    if (length == 64) return strspn(password, "0123456789abcdefABCDEF") == length;
    for (size_t i = 0; i < length; ++i) {
        unsigned char character = password[i];
        if (character < ' ' || character > '~') return false;
    }
    return true;
}

#ifdef PLC_LINKED_PROVISION
extern const char wifi_config[] asm("_binary_plc_wifi_txt_start");
#ifdef PLC_LINKED_PORT
extern const char port_config[] asm("_binary_plc_port_txt_start");
#endif

static esp_err_t load_linked_settings(network_settings_t *settings)
{
    size_t ssid_length = strcspn(wifi_config, "\r\n");
    if (!ssid_length || ssid_length > sizeof(settings->wifi.sta.ssid)) return ESP_ERR_INVALID_ARG;
    const char *password = wifi_config + ssid_length;
    if (*password == '\r') ++password;
    if (*password == '\n') ++password;
    size_t password_length = strcspn(password, "\r\n");
    if (!valid_password(password, password_length)) return ESP_ERR_INVALID_ARG;

#ifdef PLC_LINKED_PORT
    if (!parse_port(port_config, &settings->port)) return ESP_ERR_INVALID_ARG;
#endif
    memcpy(settings->wifi.sta.ssid, wifi_config, ssid_length);
    memcpy(settings->wifi.sta.password, password, password_length);
    return ESP_OK;
}
#endif

static esp_err_t read_optional_string(nvs_handle_t handle, const char *key, char *value, size_t capacity)
{
    esp_err_t result = nvs_get_str(handle, key, value, &capacity);
    if (result == ESP_ERR_NVS_NOT_FOUND) {
        *value = '\0';
        return ESP_OK;
    }
    return result;
}

static esp_err_t read_wifi(nvs_handle_t handle, wifi_config_t *wifi)
{
    char ssid[sizeof(wifi->sta.ssid) + 1];
    size_t length = sizeof(ssid);
    esp_err_t result = nvs_get_str(handle, "ssid", ssid, &length);
    if (result != ESP_OK) return result;
    if (length < 2) return ESP_ERR_INVALID_ARG;
    memcpy(wifi->sta.ssid, ssid, length - 1);

    char password[sizeof(wifi->sta.password) + 1];
    length = sizeof(password);
    result = nvs_get_str(handle, "password", password, &length);
    if (result != ESP_OK) return result;
    if (!length || !valid_password(password, length - 1)) return ESP_ERR_INVALID_ARG;
    memcpy(wifi->sta.password, password, length - 1);
    return ESP_OK;
}

static esp_err_t read_address(nvs_handle_t handle, network_settings_t *settings)
{
    char ip[16], mask[16], gateway[16], dns[16];
    esp_err_t result = read_optional_string(handle, "ip", ip, sizeof(ip));
    if (result != ESP_OK) return result;
    result = read_optional_string(handle, "mask", mask, sizeof(mask));
    if (result != ESP_OK) return result;
    result = read_optional_string(handle, "gateway", gateway, sizeof(gateway));
    if (result != ESP_OK) return result;
    result = read_optional_string(handle, "dns", dns, sizeof(dns));
    if (result != ESP_OK) return result;

    if (!*ip && !*mask && !*gateway && !*dns) return ESP_OK;
    settings->use_static_ip = true;
    settings->dns.ip.type = ESP_IPADDR_TYPE_V4;
    // Previously provisioned records without DNS can still inherit the gateway. 0.0.0.0 opts out.
    const char *dns_address = *dns ? dns : gateway;
    if (esp_netif_str_to_ip4(ip, &settings->ip.ip) != ESP_OK ||
        esp_netif_str_to_ip4(mask, &settings->ip.netmask) != ESP_OK ||
        (*gateway && esp_netif_str_to_ip4(gateway, &settings->ip.gw) != ESP_OK) ||
        (*dns_address && esp_netif_str_to_ip4(dns_address, &settings->dns.ip.u_addr.ip4) != ESP_OK))
        return ESP_ERR_INVALID_ARG;
    return ESP_OK;
}

static esp_err_t read_provision(nvs_handle_t handle, network_settings_t *settings)
{
    esp_err_t result = read_wifi(handle, &settings->wifi);
    if (result != ESP_OK) return result;
    result = read_address(handle, settings);
    if (result != ESP_OK) return result;
    char port[sizeof("65535")];
    size_t length = sizeof(port);
    result = nvs_get_str(handle, "port", port, &length);
    if (result == ESP_ERR_NVS_NOT_FOUND) return ESP_OK;
    if (result != ESP_OK) return result;
    return parse_port(port, &settings->port) ? ESP_OK : ESP_ERR_INVALID_ARG;
}

static esp_err_t load_settings(network_settings_t *settings)
{
    nvs_handle_t handle;
    esp_err_t result = nvs_flash_init_partition(PROVISION_PARTITION);
    if (result == ESP_OK) result = nvs_open_from_partition(PROVISION_PARTITION, PROVISION_NAMESPACE, NVS_READONLY, &handle);
    if (result == ESP_OK) {
        result = read_provision(handle, settings);
        nvs_close(handle);
        return result == ESP_ERR_NVS_NOT_FOUND ? ESP_ERR_INVALID_ARG : result;
    }
#ifdef PLC_LINKED_PROVISION
    if (result == ESP_ERR_NOT_FOUND || result == ESP_ERR_NVS_NOT_FOUND)
        return load_linked_settings(settings);
#endif
    return result;
}

static void wifi_event(void *argument, esp_event_base_t base, int32_t id, void *event)
{
    (void)argument;
    static int last_disconnect_reason = -1;
    if (base == IP_EVENT && id == IP_EVENT_STA_GOT_IP) {
        const ip_event_got_ip_t *address = event;
        last_disconnect_reason = -1;
        ESP_LOGI(log_tag, "Controller path: " IPSTR ":%u", IP2STR(&address->ip_info.ip), (unsigned)tcp_port);
        xEventGroupSetBits(wifi_state, has_address);
    } else if (base == WIFI_EVENT && id == WIFI_EVENT_STA_DISCONNECTED) {
        const wifi_event_sta_disconnected_t *disconnect = event;
        if (disconnect->reason != last_disconnect_reason) {
            last_disconnect_reason = disconnect->reason;
            ESP_LOGW(log_tag, "Wi-Fi disconnected (reason %d). Retrying.", last_disconnect_reason);
        }
        xEventGroupClearBits(wifi_state, has_address);
        esp_wifi_connect();
    } else if (base == WIFI_EVENT && id == WIFI_EVENT_STA_START) esp_wifi_connect();
}

static esp_err_t start_station(network_settings_t *settings)
{
    esp_err_t result = nvs_flash_init();
    if (result != ESP_OK) return result;
    result = esp_netif_init();
    if (result != ESP_OK) return result;
    result = esp_event_loop_create_default();
    if (result != ESP_OK) return result;
    station = esp_netif_create_default_wifi_sta();
    if (!station) return ESP_ERR_NO_MEM;
    if (settings->use_static_ip) {
        result = esp_netif_dhcpc_stop(station);
        if (result != ESP_OK && result != ESP_ERR_ESP_NETIF_DHCP_ALREADY_STOPPED) return result;
        result = esp_netif_set_ip_info(station, &settings->ip);
        if (result != ESP_OK) return result;
        if (settings->dns.ip.u_addr.ip4.addr) {
            result = esp_netif_set_dns_info(station, ESP_NETIF_DNS_MAIN, &settings->dns);
            if (result != ESP_OK) return result;
        }
    }
    wifi_state = xEventGroupCreate();
    if (!wifi_state) return ESP_ERR_NO_MEM;
    wifi_init_config_t init = WIFI_INIT_CONFIG_DEFAULT();
    result = esp_wifi_init(&init);
    if (result != ESP_OK) return result;
    result = esp_event_handler_register(WIFI_EVENT, ESP_EVENT_ANY_ID, wifi_event, NULL);
    if (result != ESP_OK) return result;
    result = esp_event_handler_register(IP_EVENT, IP_EVENT_STA_GOT_IP, wifi_event, NULL);
    if (result != ESP_OK) return result;
    result = esp_wifi_set_storage(WIFI_STORAGE_RAM);
    if (result != ESP_OK) return result;
    result = esp_wifi_set_mode(WIFI_MODE_STA);
    if (result != ESP_OK) return result;
    result = esp_wifi_set_config(WIFI_IF_STA, &settings->wifi);
    return result == ESP_OK ? esp_wifi_start() : result;
}

static bool transfer(int client, uint8_t *data, size_t length, bool write, const plc_wire_host_t *host)
{
    const uint64_t expires = host->now_ms(host->context) + 10000;
    while (length && host->now_ms(host->context) < expires) {
        ssize_t moved = write ? send(client, data, length, 0) : recv(client, data, length, 0);
        if (moved < 0 && errno == EINTR) continue;
        if (moved <= 0) return false;
        length -= (size_t)moved;
        data += (size_t)moved;
    }
    return length == 0;
}

static void serve(int client, const plc_wire_host_t *host, plc_wire_session_t *session, uint8_t *request, uint8_t *response)
{
    const struct timeval receive_timeout = { .tv_sec = 3 };
    const struct timeval send_timeout = { .tv_sec = 3 };
    const int no_delay = 1;
    if (setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &receive_timeout, sizeof(receive_timeout)) != 0 ||
        setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, &send_timeout, sizeof(send_timeout)) != 0) {
        ESP_LOGW(log_tag, "Could not set TCP connection timeouts.");
        return;
    }
    setsockopt(client, IPPROTO_TCP, TCP_NODELAY, &no_delay, sizeof(no_delay));

    plc_wire_reset(session);
    uint8_t header[4];
    while (transfer(client, header, sizeof(header), false, host)) {
        uint32_t length = (uint32_t)header[0] << 24 | (uint32_t)header[1] << 16 |
            (uint32_t)header[2] << 8 | header[3];
        if (!length || length > PLC_WIRE_REQUEST_MAX || !transfer(client, request, length, false, host)) break;
        bool upload = plc_wire_request_is_upload(request, length);
        uint8_t *reply = upload ? request : response;
        size_t capacity = upload ? PLC_WIRE_REQUEST_MAX : PLC_WIRE_RESPONSE_MAX;
        size_t reply_length = plc_wire_handle(session, host, request, length, reply, capacity);
        if (!reply_length) break;
        header[0] = (uint8_t)(reply_length >> 24);
        header[1] = (uint8_t)(reply_length >> 16);
        header[2] = (uint8_t)(reply_length >> 8);
        header[3] = (uint8_t)reply_length;
        if (!transfer(client, header, sizeof(header), true, host) ||
            !transfer(client, reply, reply_length, true, host)) break;
    }
}

static void listen_task(void *argument)
{
    const plc_wire_host_t *host = argument;
    xEventGroupWaitBits(wifi_state, has_address, pdFALSE, pdTRUE, portMAX_DELAY);
    plc_wire_session_t *session = malloc(sizeof(*session));
    uint8_t *request = malloc(PLC_WIRE_REQUEST_MAX);
    uint8_t *response = malloc(PLC_WIRE_RESPONSE_MAX);
    int listener = -1;
    if (!session || !request || !response) {
        ESP_LOGE(log_tag, "Insufficient memory for the network listener.");
        goto done;
    }
    listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    if (listener < 0) goto socket_error;
    const int reuse = 1;
    setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof(reuse));
    const struct sockaddr_in address = {
        .sin_family = AF_INET, .sin_port = htons(tcp_port), .sin_addr.s_addr = htonl(INADDR_ANY)
    };
    if (bind(listener, (const struct sockaddr *)&address, sizeof(address)) != 0 || listen(listener, 1) != 0)
        goto socket_error;
    xEventGroupSetBits(wifi_state, listener_ready);
    ESP_LOGI(log_tag, "Listening for editor connections on TCP %u.", (unsigned)tcp_port);
    for (;;) {
        struct sockaddr_in peer;
        socklen_t length = sizeof(peer);
        int client = accept(listener, (struct sockaddr *)&peer, &length);
        if (client >= 0) {
            serve(client, host, session, request, response);
            close(client);
        } else vTaskDelay(pdMS_TO_TICKS(250));
    }

socket_error:
    ESP_LOGE(log_tag, "Could not start the network listener.");
done:
    if (listener >= 0) close(listener);
    free(response);
    free(request);
    free(session);
    vTaskDelete(NULL);
}

void plc_network_start(const plc_wire_host_t *host)
{
    network_settings_t settings = { .wifi.sta.threshold.authmode = WIFI_AUTH_WPA2_PSK, .port = PLC_WIRE_PORT };
    esp_err_t status = load_settings(&settings);
    if (status == ESP_ERR_NVS_NOT_FOUND) {
        ESP_LOGI(log_tag, "No network settings provisioned. The USB console is available.");
        return;
    }
    if (status == ESP_OK) {
        tcp_port = settings.port;
        status = start_station(&settings);
    }
    if (status != ESP_OK) {
        ESP_LOGE(log_tag, "Wi-Fi setup: %s. The USB console is still available.", esp_err_to_name(status));
        return;
    }
    if (xTaskCreate(listen_task, "plc_network", 12288, (void *)host, 3, NULL) != pdPASS) {
        ESP_LOGE(log_tag, "Could not start the network task.");
    }
}

void plc_network_print_status(void)
{
    EventBits_t state = wifi_state ? xEventGroupGetBits(wifi_state) : 0;
    esp_netif_ip_info_t address;
    if (!(state & has_address) || esp_netif_get_ip_info(station, &address) != ESP_OK || !address.ip.addr) {
        puts("PLC_NETWORK OFFLINE");
        return;
    }
    printf("PLC_NETWORK " IPSTR " %u %s\n", IP2STR(&address.ip), (unsigned)tcp_port,
        state & listener_ready ? "READY" : "WAITING_TCP");
}

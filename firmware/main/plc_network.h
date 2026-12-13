#ifndef PLC_NETWORK_H
#define PLC_NETWORK_H

#include "plc_wire.h"

void plc_network_start(const plc_wire_host_t *host);
void plc_network_print_status(void);

#endif

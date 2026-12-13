#pragma once

#include <Arduino.h>

using gpio_num_t = uint8_t;
inline void gpio_set_level(gpio_num_t pin, uint8_t level) { digitalWrite(pin, level); }

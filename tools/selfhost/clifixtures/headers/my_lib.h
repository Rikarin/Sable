#ifndef MY_LIB_H
#define MY_LIB_H

#include <stdint.h>

#define MY_LIB_VERSION 3

typedef struct my_point {
    int32_t x;
    int32_t y;
} my_point;

int32_t my_add(int32_t a, int32_t b);
void my_move(my_point *point, int32_t dx);

#endif

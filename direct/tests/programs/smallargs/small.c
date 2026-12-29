// Вызывает метод с мусором в старших битах аргумента и возвращает короткое значение с мусором в старших битах регистра.
#include <stdint.h>

int call_bool(void *to, int value) { return ((int (*)(int))to)(value); }
int take_bool(uint8_t x) { return x * 7; }
__attribute__((naked)) uint8_t give_bool(int value) { __asm__("mov %edi, %eax\n ret"); }
int call_sbyte(void *to, int value) { return ((int (*)(int))to)(value); }
int take_sbyte(int8_t x) { return x * 7; }
__attribute__((naked)) int8_t give_sbyte(int value) { __asm__("mov %edi, %eax\n ret"); }
int call_byte(void *to, int value) { return ((int (*)(int))to)(value); }
int take_byte(uint8_t x) { return x * 7; }
__attribute__((naked)) uint8_t give_byte(int value) { __asm__("mov %edi, %eax\n ret"); }
int call_short(void *to, int value) { return ((int (*)(int))to)(value); }
int take_short(int16_t x) { return x * 7; }
__attribute__((naked)) int16_t give_short(int value) { __asm__("mov %edi, %eax\n ret"); }
int call_ushort(void *to, int value) { return ((int (*)(int))to)(value); }
int take_ushort(uint16_t x) { return x * 7; }
__attribute__((naked)) uint16_t give_ushort(int value) { __asm__("mov %edi, %eax\n ret"); }
int call_char(void *to, int value) { return ((int (*)(int))to)(value); }
int take_char(uint16_t x) { return x * 7; }
__attribute__((naked)) uint16_t give_char(int value) { __asm__("mov %edi, %eax\n ret"); }

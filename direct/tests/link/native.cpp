// Статическая библиотека пользователя: исключения C++, поточные переменные, конструкторы, слабые и общие символы, данные из libc.
#include <algorithm>
#include <cerrno>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

extern "C" int managed_twice(int value);
extern "C" __attribute__((weak)) int nobody_defines_this();
extern char** environ;

static thread_local int counter = 100;
static thread_local std::string text = "start";
static std::vector<int> constructed = {3, 1, 2};
int zeroed[1000];
static int (*const table[])(int) = {managed_twice, abs};

namespace {
struct Widget {
    virtual ~Widget() = default;
    virtual int Value() const { return 7; }
};
struct Big : Widget {
    int Value() const override { return 70; }
};
}

extern "C" int native_exceptions(int depth) {
    try {
        if (depth == 0)
            throw std::out_of_range("bottom");
        std::string guard(100, 'x');
        return native_exceptions(depth - 1) + (int)guard.size();
    } catch (const std::invalid_argument&) {
        return -1;
    } catch (const std::exception& e) {
        if (depth < 3)
            throw;
        return (int)strlen(e.what());
    }
}

extern "C" int native_threads() {
    int total = 0;
    std::mutex lock;
    std::vector<std::thread> threads;
    for (int i = 0; i < 4; i++)
        threads.emplace_back([&, i] {
            counter += i;
            text += std::to_string(i);
            std::lock_guard<std::mutex> hold(lock);
            total += counter + (int)text.size();
        });
    for (auto& t : threads)
        t.join();
    return total * 1000 + counter;
}

extern "C" int native_misc() {
    std::sort(constructed.begin(), constructed.end());
    int result = constructed[0] * 100 + constructed[1] * 10 + constructed[2];
    Widget* w = new Big;
    result += dynamic_cast<Big*>(w) != nullptr ? w->Value() * 1000 : 0;
    delete w;
    result += nobody_defines_this ? 1000000 : 0;
    result += zeroed[999];
    result += environ != nullptr && getenv("PATH") != nullptr ? 5 : 0;
    std::map<std::string, int> names{{"a", 1}, {"b", 2}};
    return result + names["b"] + table[0](4) + table[1](-9);
}

extern "C" int native_calls_back(int (*callback)(int), int times) {
    int sum = 0;
    for (int i = 0; i < times; i++)
        sum += callback(i);
    return sum;
}

extern "C" void native_print(const char* what) {
    fprintf(stdout, "native: %s\n", what);
    fflush(stdout);
}
extern "C" int native_errno() {
    errno = 33;
    return -1;
}
extern "C" { int shared_counter = 41; }

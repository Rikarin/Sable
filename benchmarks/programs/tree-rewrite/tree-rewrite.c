// Manually-managed port of tree-rewrite.sb (see ../README.md).
//
// One malloc per Node, as one Sable class instance is one heap object. A
// rewrite of a node the program alone holds changes it in place, as a C
// programmer who owns the tree would, and as Sable's reuse makes its own
// (ReuseMemory, #637, #753); a new leaf is a malloc. The tree is freed at
// the end. Int arithmetic is checked, as Sable's is.

#include "../../support/c/bench.h"
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

static _Noreturn void trap(const char *message) {
    fflush(stdout);
    fprintf(stderr, "fatal error: %s\n", message);
    abort();
}

static inline int64_t add_i(int64_t a, int64_t b) {
    int64_t r;
    if (__builtin_add_overflow(a, b, &r)) trap("integer overflow");
    return r;
}

static inline int64_t mul_i(int64_t a, int64_t b) {
    int64_t r;
    if (__builtin_mul_overflow(a, b, &r)) trap("integer overflow");
    return r;
}

typedef struct Node {
    int64_t key;
    int64_t value;
    struct Node *left;
    struct Node *right;
} Node;

static Node *node_new(int64_t key, int64_t value, Node *left, Node *right) {
    Node *node = malloc(sizeof(Node));
    if (node == NULL) trap("out of memory");
    node->key = key;
    node->value = value;
    node->left = left;
    node->right = right;
    return node;
}

static void node_free(Node *node) {
    if (node == NULL) return;
    node_free(node->left);
    node_free(node->right);
    free(node);
}

static Node *build(int64_t low, int64_t high) {
    if (low >= high) {
        return NULL;
    }
    int64_t middle = low + (high - low) / 2;
    Node *left = build(low, middle);
    Node *right = build(add_i(middle, 1), high);
    return node_new(middle, middle, left, right);
}

static Node *bump(Node *node) {
    if (node == NULL) {
        return NULL;
    }
    node->value = add_i(node->value, 1);
    node->left = bump(node->left);
    node->right = bump(node->right);
    return node;
}

static Node *insert(Node *node, int64_t key) {
    if (node == NULL) {
        return node_new(key, key, NULL, NULL);
    }
    if (key < node->key) {
        node->left = insert(node->left, key);
    } else if (key > node->key) {
        node->right = insert(node->right, key);
    } else {
        node->value = add_i(node->value, key);
    }
    return node;
}

static int64_t sum(const Node *node) {
    if (node == NULL) {
        return 0;
    }
    return add_i(add_i(node->value, sum(node->left)), sum(node->right));
}

static int64_t count(const Node *node) {
    if (node == NULL) {
        return 0;
    }
    return add_i(add_i(1, count(node->left)), count(node->right));
}

static void program(void) {
    const int64_t size = (int64_t)1 << 16;
    Node *tree = build(0, size);
    for (int64_t round = 0; round < 20; round = add_i(round, 1)) {
        tree = bump(tree);
    }
    for (int64_t i = 0; i < 20000; i = add_i(i, 1)) {
        tree = insert(tree, mul_i(i, 7919) % mul_i(size, 2));
    }
    bench_printf("%lld nodes, values summing to %lld\n", (long long)count(tree), (long long)sum(tree));
    node_free(tree);
}

BENCH_MAIN(program)

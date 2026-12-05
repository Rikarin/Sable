"""Syllable machines: HarfBuzz's Ragel grammars, compiled to DFAs."""

import re


def parse(text, names):
    """The expression as a tree: ('sym', set), ('cat', a, b), ('alt', a, b),
    ('star', a), ('opt', a), ('plus', a), ('eps',). `names` maps a name to a
    category set or an earlier tree."""
    tokens = re.findall(r"[A-Za-z_][A-Za-z_0-9]*|[()|?*+.]", text)
    at = 0

    def peek():
        return tokens[at] if at < len(tokens) else None

    def take():
        nonlocal at
        at += 1
        return tokens[at - 1]

    def alternation():
        left = concatenation()
        while peek() == "|":
            take()
            left = ("alt", left, concatenation())
        return left

    def concatenation():
        items = []
        while peek() not in (None, "|", ")"):
            if peek() == ".":
                take()
                continue
            items.append(postfix())
        if not items:
            return ("eps",)
        result = items[0]
        for item in items[1:]:
            result = ("cat", result, item)
        return result

    def postfix():
        node = primary()
        while peek() in ("?", "*", "+"):
            node = ({"?": "opt", "*": "star", "+": "plus"}[take()], node)
        return node

    def primary():
        token = take()
        if token == "(":
            node = alternation()
            assert take() == ")"
            return node
        value = names[token]
        return ("sym", frozenset(value)) if isinstance(value, (set, frozenset)) else value

    tree = alternation()
    assert at == len(tokens), (text, tokens[at:])
    return tree


class Nfa:
    def __init__(self):
        self.edges = []  # per state: list of (symbols or None, target)

    def state(self):
        self.edges.append([])
        return len(self.edges) - 1

    def build(self, node):
        """The start and end states of the fragment."""
        kind = node[0]
        if kind == "sym":
            s, e = self.state(), self.state()
            self.edges[s].append((node[1], e))
            return s, e
        if kind == "eps":
            s = self.state()
            return s, s
        if kind == "cat":
            s1, e1 = self.build(node[1])
            s2, e2 = self.build(node[2])
            self.edges[e1].append((None, s2))
            return s1, e2
        if kind == "alt":
            s, e = self.state(), self.state()
            for part in node[1:]:
                ps, pe = self.build(part)
                self.edges[s].append((None, ps))
                self.edges[pe].append((None, e))
            return s, e
        s, e = self.state(), self.state()
        ps, pe = self.build(node[1])
        self.edges[s].append((None, ps))
        self.edges[pe].append((None, e))
        if kind in ("opt", "star"):
            self.edges[s].append((None, e))
        if kind in ("star", "plus"):
            self.edges[pe].append((None, ps))
        return s, e

    def closure(self, states):
        stack, seen = list(states), set(states)
        while stack:
            for symbols, target in self.edges[stack.pop()]:
                if symbols is None and target not in seen:
                    seen.add(target)
                    stack.append(target)
        return frozenset(seen)


def compile_machine(tokens, categories):
    """A scanner of the tokens (trees, the first wins a tie) over the
    categories 0..categories-1: the DFA's transitions, a row of each state
    (0 is none, the start is 1), and each state's token (0 none, k + 1 the
    k-th)."""
    nfa = Nfa()
    start = nfa.state()
    accepts = {}
    for k, tree in enumerate(tokens):
        s, e = nfa.build(tree)
        nfa.edges[start].append((None, s))
        accepts[e] = k
    first = nfa.closure([start])
    states = {first: 1}
    order = [first]
    rows = []
    finals = []
    while len(rows) < len(order):
        current = order[len(rows)]
        row = []
        for c in range(categories):
            targets = [t for s in current for symbols, t in nfa.edges[s] if symbols is not None and c in symbols]
            if not targets:
                row.append(0)
                continue
            target = nfa.closure(targets)
            if target not in states:
                states[target] = len(order) + 1
                order.append(target)
            row.append(states[target])
        rows.append(row)
        found = [accepts[s] for s in current if s in accepts]
        finals.append(min(found) + 1 if found else 0)
    return rows, finals


def grammar(text, categories):
    """The named expressions of a grammar's lines (`name = expression;`),
    over the named categories."""
    names = {name: {value} for name, value in categories.items()}
    names["any"] = set(range(max(categories.values()) + 1))
    for statement in text.split(";"):
        statement = re.sub(r"#[^\n]*", "", statement).strip()
        if not statement:
            continue
        name, _, expression = statement.partition("=")
        names[name.strip()] = parse(expression, names)
    return names


def scan(rows, finals, cats):
    """The syllables of the categories, as (start, end, token)."""
    out = []
    i = 0
    while i < len(cats):
        state, j, last = 1, i, None
        while j < len(cats) and cats[j] < len(rows[0]):
            state = rows[state - 1][cats[j]]
            if state == 0:
                break
            j += 1
            if finals[state - 1]:
                last = (j, finals[state - 1] - 1)
        if last is None:
            last = (i + 1, None)
        out.append((i, last[0], last[1]))
        i = last[0]
    return out


def minimized(rows, finals):
    """The DFA with states that act alike made one (Moore's refinement); the
    start stays 1."""
    n = len(rows)
    group = [finals[s] for s in range(n)]
    while True:
        keys = {}
        new = []
        for s in range(n):
            key = (group[s],) + tuple(group[t - 1] if t else -1 for t in rows[s])
            new.append(keys.setdefault(key, len(keys)))
        if len(keys) == len(set(group)):
            group = new
            break
        group = new
    # Number the groups so that the start's is 1.
    number = {group[0]: 1}
    for s in range(n):
        number.setdefault(group[s], len(number) + 1)
    out_rows = [None] * len(number)
    out_finals = [0] * len(number)
    for s in range(n):
        k = number[group[s]] - 1
        out_rows[k] = [number[group[t - 1]] if t else 0 for t in rows[s]]
        out_finals[k] = finals[s]
    return out_rows, out_finals

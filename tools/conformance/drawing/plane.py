"""Transforms of the plane and an image sampled on it, as canvas.py and
color.py draw with: a transform is [a, b, c, d, e, f], of row vectors, as
Matrix3x2 and SVG's matrix(a b c d e f) are."""

import math

IDENTITY = [1.0, 0.0, 0.0, 1.0, 0.0, 0.0]


def multiply(a, b):
    """The transform that is a, then b."""
    return [a[0] * b[0] + a[1] * b[2], a[0] * b[1] + a[1] * b[3],
            a[2] * b[0] + a[3] * b[2], a[2] * b[1] + a[3] * b[3],
            a[4] * b[0] + a[5] * b[2] + b[4], a[4] * b[1] + a[5] * b[3] + b[5]]


def invert(m):
    """The transform that undoes it, or None where none does."""
    d = m[0] * m[3] - m[1] * m[2]
    if d == 0:
        return None
    return [m[3] / d, -m[1] / d, -m[2] / d, m[0] / d,
            (m[2] * m[5] - m[4] * m[3]) / d, (m[4] * m[1] - m[0] * m[5]) / d]


def apply(m, x, y):
    return (x * m[0] + y * m[2] + m[4], x * m[1] + y * m[3] + m[5])


def bilinear(texel, u, v):
    """The color at (u, v) of an image whose pixel (i, j), texel(i, j), is the
    square (i, j) to (i + 1, j + 1): between the centers of the four nearest."""
    u, v = u - 0.5, v - 0.5
    i, j = math.floor(u), math.floor(v)
    fx, fy = u - i, v - j
    q = [texel(i, j), texel(i + 1, j), texel(i, j + 1), texel(i + 1, j + 1)]
    w = [(1 - fx) * (1 - fy), fx * (1 - fy), (1 - fx) * fy, fx * fy]
    return tuple(sum(q[k][c] * w[k] for k in range(4)) for c in range(4))

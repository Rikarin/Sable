#!/usr/bin/env python3
"""Sable.Math.Tensors' linear algebra, with what NumPy's linalg gives for each.

    python3 -I tools/conformance/tensors/numpy_linalg_cases.py > tests/lib/Sable.Math.Tensors/NumpyLinearAlgebraTests.sb

Writes the Sable test file of determinants, inverses, solves, the Cholesky, QR
and singular value decompositions, symmetric eigendecompositions, eigenvalues,
eigenvectors, least squares, ranks, norms, traces, pseudoinverses and condition
numbers: each case's matrix (small multiples of an eighth, so
exact in any float), and NumPy's float64 results to 10 significant digits, so
that what one LAPACK build and another round differently does not change the
file. The tests compare within tolerances they state. CI's NumPy job runs this
again and checks the file in the repository is what it makes.

What depends on a convention LAPACK keeps and the library need not (the signs
of Q's columns and R's rows, of singular and eigen vectors) is checked by what
does not: the factors' product, their orthogonality, and the values.
"""

import sys

import numpy as np

SIGNIFICANT = 10


def pattern(rows, columns, seed, diagonal=0.0):
    a = np.empty((rows, columns))
    for i in range(rows):
        for j in range(columns):
            a[i, j] = ((i * 7 + j * 3 + seed) % 11) / 8 - 0.5
            if i == j:
                a[i, j] += diagonal
    return a


def number(x, scale=1.0):
    x = float(x)
    # What is zero but for rounding (an imaginary part, an element R or an
    # inverse has as 1e-17) is 0, whose sign and digits no LAPACK agrees on.
    if abs(x) < 1e-11 * scale:
        return "0.0"
    return repr(float(f"{x:.{SIGNIFICANT}g}"))


def elements(array):
    flat = np.asarray(array, dtype=np.float64).reshape(-1)
    scale = max([1.0] + [abs(float(x)) for x in flat])
    return "[" + ", ".join(number(x, scale) for x in flat) + "]"


def exact(array):
    return "[" + ", ".join(repr(float(x)) for x in np.asarray(array).reshape(-1)) + "]"


def shape(array):
    return "[" + ", ".join(str(n) for n in np.asarray(array).shape) + "]"


def matrix(array):
    return f"Tensor(shape: {shape(array)}, elements: {exact(array)})"


square = [
    ("one", pattern(1, 1, 3, 1.0)),
    ("two", pattern(2, 2, 1)),
    ("three", pattern(3, 3, 2, 0.5)),
    ("five", pattern(5, 5, 4)),
    ("eight", pattern(8, 8, 1, 1.0)),
]
symmetric = [(name, a @ a.T + np.eye(a.shape[0])) for name, a in square]
rectangular = [
    ("tall", pattern(5, 3, 2)),
    ("wide", pattern(3, 5, 6)),
    ("column", pattern(4, 1, 5)),
]
rotations = [
    ("rotation", np.array([[0.0, -1.0, 0.0], [1.0, 0.0, 0.0], [0.0, 0.0, 2.0]])),
    # (x² + 1)(x² - 2x + 5): ±i and 1 ± 2i.
    ("companion", np.array([[0.0, 0.0, 0.0, -5.0], [1.0, 0.0, 0.0, 2.0], [0.0, 1.0, 0.0, -6.0], [0.0, 0.0, 1.0, 2.0]])),
]
deficient = pattern(4, 2, 3) @ pattern(2, 4, 7)

out = []
emit = out.append
emit(f"""module NumpyLinearAlgebraTests

// What NumPy's linalg makes of Sable.Math.Tensors' linear algebra: written by
// tools/conformance/tensors/numpy_linalg_cases.py, which is run again to
// check them. Inputs are small multiples of an eighth; NumPy's float64 results
// are to {SIGNIFICANT} significant digits. F64 results must be within
// 1e-9 of NumPy's, scaled by the greatest of them (and of 1); F32 results
// within 1e-4, the matrices being well conditioned. A sign that is a
// convention (Q's columns, R's rows, singular and eigen vectors) is checked
// by the factors' product and their orthogonality instead.

import Sable.Math
import Sable.Math.Tensors
import Sable.Testing

fn largest(_ values: F64[:]) -> F64 {{
    var most = 1.0
    for v in values {{
        most = most > v.abs() ? most : v.abs()
    }}

    return most
}}

/// The first element not within the tolerance of the one expected, scaled by
/// the greatest of those: a NaN is within none.
fn firstApart(_ actual: F64[:], _ expected: F64[:], tolerance: F64) -> Int? {{
    let scale = largest(expected) * tolerance
    return (0..<actual.count).firstIndex(where: {{ !((actual[$0] - expected[$0]).abs() <= scale) }})
}}

fn expectClose(_ actual: F64[:], _ expected: F64[:], tolerance: F64 = 1e-9, file: String = #file, line: Int = #line) {{
    expect(actual.count == expected.count, "\\(actual.count) elements, not \\(expected.count)", file: file, line: line)
    if let i = firstApart(actual, expected, tolerance: tolerance) {{
        expect(false, "element \\(i): \\(actual[i]), not \\(expected[i])", file: file, line: line)
    }}
}}

fn expectClose(_ actual: F32[:], _ expected: F64[:], file: String = #file, line: Int = #line) {{
    var wide: F64[] = []
    for v in actual {{
        wide.append(F64(v))
    }}

    expectClose(wide, expected, tolerance: 1e-4, file: file, line: line)
}}

fn narrowed(_ t: Tensor<F64>) -> Tensor<F32> => t.map {{ F32($0) }}

/// Fails unless the columns of q (rows x columns) are orthonormal.
fn expectOrthonormalColumns(_ q: Tensor<F64>, file: String = #file, line: Int = #line) {{
    let product = Tensor.matmul(q.transposed(), q)
    let n = q.shape[1]
    expectClose(product.toArray(), Tensor<F64>(shape: [n, n]) {{ $0[0] == $0[1] ? 1.0 : 0.0 }}.toArray(), file: file, line: line)
}}

/// Fails unless A V = V Λ and V's columns are of length 1.
fn expectEigenvectors(_ a: Tensor<F64>, _ e: Eigendecomposition<F64>, file: String = #file, line: Int = #line) {{
    let product = Tensor.matmul(a.map {{ Complex($0, 0) }}, e.vectors)
    let scaled = Tensor<Complex<F64>>(shape: a.shape) {{ e.vectors[$0[0], $0[1]] * e.values[$0[1]] }}
    expectClose(product.toArray().map {{ $0.real }}, scaled.toArray().map {{ $0.real }}, file: file, line: line)
    expectClose(product.toArray().map {{ $0.imaginary }}, scaled.toArray().map {{ $0.imaginary }}, file: file, line: line)
    let squares = e.vectors.map {{ $0.real * $0.real + $0.imaginary * $0.imaginary }}
    expectClose(squares.sum(axis: 0).toArray(), F64[](repeating: 1, count: e.values.count), file: file, line: line)
}}

/// The diagonal matrix of the values.
fn diagonal(_ values: F64[:]) -> Tensor<F64> => Tensor(shape: [values.count, values.count]) {{ $0[0] == $0[1] ? values[$0[0]] : 0.0 }}

@test
fn aNanIsCloseToNoNumber() {{
    expect(firstApart([1.0, F64.nan], [1.0, 2.0], tolerance: 1e-4) == 1)
    expect(firstApart([1.0, 2.0], [F64.nan, 2.0], tolerance: 1e-4) == 0)
    expect(firstApart([1.0, 2.0], [1.0, 2.0], tolerance: 0) == none)
}}
""")

for name, a in square:
    det = np.linalg.det(a)
    inv = np.linalg.inv(a)
    n = a.shape[0]
    b = np.arange(1, n + 1, dtype=np.float64)
    bb = np.stack([b, b[::-1] - 2.5], axis=1)
    emit(f"""
@test
fn {name}DeterminantInverseAndSolve() {{
    let a = {matrix(a)}
    expectClose([a.determinant()], [{number(det)}])
    expectClose(a.inverse()!.toArray(), {elements(inv)})
    expectClose(Tensor.solve(a, Tensor(shape: [{n}], elements: {exact(b)}))!.toArray(), {elements(np.linalg.solve(a, b))})
    expectClose(Tensor.solve(a, Tensor(shape: [{n}, 2], elements: {exact(bb)}))!.toArray(), {elements(np.linalg.solve(a, bb))})
    expectClose([narrowed(a).determinant()], [{number(det)}])
    expectClose(narrowed(a).inverse()!.toArray(), {elements(inv)})
    let (sign, logarithm) = LUFactorization.factor(a).logDeterminant
    expectClose([sign, logarithm], {elements(np.linalg.slogdet(a))})
    let (sign32, logarithm32) = LUFactorization.factor(narrowed(a)).logDeterminant
    expectClose([sign32, logarithm32], {elements(np.linalg.slogdet(a))})
    // P A = L U.
    let lu = LUFactorization.factor(a)
    let rows = a.toArray()
    var permuted: F64[] = []
    for i in 0..<{n} {{
        for j in 0..<{n} {{
            permuted.append(rows[lu.rowOrder[i] * {n} + j])
        }}
    }}

    expectClose(Tensor.matmul(lu.lower, lu.upper).toArray(), permuted)
}}
""")

for name, a in symmetric:
    n = a.shape[0]
    chol = np.linalg.cholesky(a)
    values = np.linalg.eigvalsh(a)
    emit(f"""
@test
fn {name}SymmetricCholeskyAndEigen() {{
    let a = {matrix(a)}
    expectClose(CholeskyFactorization.factor(a)!.lower.toArray(), {elements(chol)})
    expectClose(CholeskyFactorization.factor(narrowed(a))!.lower.toArray(), {elements(chol)})
    expectClose([CholeskyFactorization.factor(a)!.logDeterminant.logarithm], [{number(np.linalg.slogdet(a)[1])}])
    let e = SymmetricEigendecomposition.factor(a)
    expectClose(e.values, {elements(values)})
    expectClose(SymmetricEigendecomposition.factor(narrowed(a)).values, {elements(values)})
    expectOrthonormalColumns(e.vectors)
    // A V = V Λ.
    expectClose(Tensor.matmul(a, e.vectors).toArray(), Tensor.matmul(e.vectors, diagonal(e.values)).toArray())
}}
""")

for name, a in square + rectangular + [("deficient", deficient)]:
    m, n = a.shape
    k = min(m, n)
    s = np.linalg.svd(a, compute_uv=False)
    q, r = np.linalg.qr(a)
    rank = np.linalg.matrix_rank(a)
    inverse = np.linalg.pinv(a, rcond=1e-12)
    b = np.arange(1, m + 1, dtype=np.float64) * 0.5 - 1
    bb = np.stack([b, b[::-1] * 2 + 0.5], axis=1)
    # What is infinite but for rounding.
    condition = f"expectClose([svd.conditionNumber], [{number(np.linalg.cond(a))}])" if rank == k else "expect(svd.conditionNumber > 1e14)"
    emit(f"""
@test
fn {name}QRAndSingularValues() {{
    let a = {matrix(a)}
    let svd = SingularValueDecomposition.factor(a)
    expectClose(svd.singularValues, {elements(s)})
    expectClose(SingularValueDecomposition.factor(narrowed(a)).singularValues, {elements(s)})
    expect(svd.rank() == {rank})
    {condition}
    expectClose(svd.pseudoinverse().toArray(), {elements(inverse)})
    expectClose(svd.solve(Tensor(shape: [{m}], elements: {exact(b)})).toArray(), {elements(np.linalg.lstsq(a, b, rcond=None)[0])})
    expectClose(svd.solve(Tensor(shape: [{m}, 2], elements: {exact(bb)})).toArray(), {elements(np.linalg.lstsq(a, bb, rcond=None)[0])})
    expectClose([a.norm(), a.trace()], {elements([np.linalg.norm(a), np.trace(a)])})
    expectClose([narrowed(a).norm(), narrowed(a).trace()], {elements([np.linalg.norm(a), np.trace(a)])})
    expect(a.diagonal().toArray() == {exact(np.diagonal(a))} && a.view.transposed().diagonal() == a.diagonal())
    expect(svd.u.shape == [{m}, {k}] && svd.vt.shape == [{k}, {n}])
    expectOrthonormalColumns(svd.u)
    expectOrthonormalColumns(svd.vt.transposed())
    expectClose(Tensor.matmul(.matmul(svd.u, diagonal(svd.singularValues)), svd.vt).toArray(), a.toArray())
    // NumPy's R, each row's sign made ours.
    let qr = QRFactorization.factor(a)
    expect(qr.q.shape == [{m}, {k}] && qr.r.shape == [{k}, {n}])
    expectOrthonormalColumns(qr.q)
    expectClose(Tensor.matmul(qr.q, qr.r).toArray(), a.toArray())
    let theirs = {elements(r)}
    let ours = qr.r.toArray()
    var signed: F64[] = []
    for i in 0..<{k} {{
        let flip = (ours[i * {n} + i] < 0) != (theirs[i * {n} + i] < 0)
        for j in 0..<{n} {{
            signed.append(flip ? -theirs[i * {n} + j] : theirs[i * {n} + j])
        }}
    }}

    expectClose(ours, signed)
}}
""")

for name, a in rectangular[:1] + [("square", square[3][1])]:
    m, n = a.shape
    b = np.arange(1, m + 1, dtype=np.float64) * 0.5 - 1
    x = np.linalg.lstsq(a, b, rcond=None)[0]
    emit(f"""
@test
fn {name}LeastSquares() {{
    let a = {matrix(a)}
    let x = QRFactorization.factor(a).solve(Tensor(shape: [{m}], elements: {exact(b)}))!
    expectClose(x.toArray(), {elements(x)})
}}
""")

for name, a in [(n, a) for n, a in square] + rotations:
    values = np.linalg.eigvals(a)
    values = sorted(values, key=lambda v: (v.real, v.imag))
    emit(f"""
@test
fn {name}Eigenvalues() {{
    let a = {matrix(a)}
    let values = a.eigenvalues()!
    var real: F64[] = []
    var imaginary: F64[] = []
    for v in values {{
        real.append(v.real)
        imaginary.append(v.imaginary)
    }}

    expectClose(real, {elements([v.real for v in values])})
    expectClose(imaginary, {elements([v.imag for v in values])})
    var real32: F32[] = []
    for v in narrowed(a).eigenvalues()! {{
        real32.append(v.real)
    }}

    expectClose(real32, {elements([v.real for v in values])})
    let e = Eigendecomposition.factor(a)!
    expectClose(e.values.map {{ $0.real }}, real)
    expectClose(e.values.map {{ $0.imaginary }}, imaginary)
    expectEigenvectors(a, e)
}}
""")

sys.stdout.buffer.write("".join(out).encode("utf-8"))

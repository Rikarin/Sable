#!/usr/bin/env python3
"""Sable.Math.Sparse against dense Gaussian elimination on SuiteSparse matrices.

    python3 -I tools/conformance/sparse/run.py <data>

<data> is what fetch.py makes. Each matrix (matrices.py lists them and which
solvers each is given) is solved by each of its solvers and by dense Gaussian
elimination with partial pivoting (of the normal equations for a fit), both in
answer.sb, for a right-hand side of A·x with x fixed. A direct solver passes
with a relative residual under 1e-12 and a relative difference from the dense
solution under 1e-6 (bcsstk14's condition number is near 1e10), or what
matrices.py allows of an ill-conditioned one; an iterative
one must say it converged, have a true relative residual within 1.01 times its
tolerance of 1e-10, and differ from the dense solution by under 1e-4. A fit
(LSQR, LSMR, CGLS) passes with ‖Aᵀr‖/(‖A‖²‖x‖) under 1e-9 and a difference
under 1e-5. LOBPCG passes where its three least eigenvalues are within 1e-8 of
the largest eigenvalue of those of dense Jacobi rotations."""

import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
from common import Tally, ask, build, parser
from matrices import MATRICES

DIRECT = {"cholesky", "ldlt", "lu"}
FIT = {"lsqr", "lsmr", "cgls"}


def passes(solver, residual, difference, converged, limit):
    if solver == "lobpcg":
        return converged and difference < 1e-8
    if solver in DIRECT:
        return residual < 1e-12 and difference < limit
    if solver in FIT:
        return residual < 1e-9 and difference < 1e-5
    return converged and residual <= 1.01e-10 and difference < 1e-4


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="what fetch.py made")
    data = arguments.parse_args().data
    requests = []
    for path, (_, kind, solvers, *limit) in MATRICES.items():
        file = data / (path.replace("/", "_") + ".mtx")
        if not file.exists():
            sys.exit(f"{file} is missing: run fetch.py first")
        for solver in solvers:
            requests.append((path, kind, solver, limit[0] if limit else 1e-6, f"{solver}\t{file}"))
    executable = build(pathlib.Path(__file__).resolve().parent / "answer.sb")
    answers = ask(executable, [line for *_, line in requests])
    tally = Tally()
    for (path, kind, solver, limit, _), answer in zip(requests, answers):
        residual, difference, iterations, converged = answer.split()
        residual = float(residual)
        difference = float(difference)
        passed = passes(solver, residual, difference, converged == "1", limit)
        print(f"{path:16} {solver:9} residual {residual:9.2e}  difference {difference:9.2e}  {iterations:>6} iterations")
        tally.check(f"{kind} {solver}", passed, f"{path}: {answer}")
    tally.finish()


if __name__ == "__main__":
    main()

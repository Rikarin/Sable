"""The SuiteSparse Matrix Collection's matrices the suite solves: each
archive's SHA-256, what kind of system it is, and which solvers are asked of
it, and, where the matrix is so ill-conditioned that the dense solution is
itself that far off, how far a direct solver's may differ from it. The
archives are https://sparse.tamu.edu/MM/<group>/<name>.tar.gz. west0067 and
gre_115 have no ILU that a Krylov method converges with, and fs_183_1's
condition number is near 1e13: those are given LU alone."""

DIRECT_SPD = ["cholesky", "ldlt"]
ITERATIVE_SPD = ["cg", "cg-amg", "minres"]
GENERAL = ["lu", "gmres", "bicgstab"]
FIT = ["lsqr", "lsmr", "cgls"]

# group/name: (SHA-256 of the archive, kind, solvers[, a direct solver's
# largest difference from the dense solution])
MATRICES = {
    "HB/bcsstk01": ("fbc7d883fbb1048ae7e98b12fd5b7c49fa68e0ec070b60f45047db44f63ba984", "spd", DIRECT_SPD + ITERATIVE_SPD + ["lobpcg"]),
    "HB/nos4": ("ec2323a5195db153fd6ae32ff537b22eb47f08e73949754b71f8d4104358f10f", "spd", DIRECT_SPD + ITERATIVE_SPD + ["lobpcg"]),
    "HB/lund_a": ("c1a768295f83161936869bb429edf37b5437e71d5f46c55165b1efc3dbc602cf", "spd", DIRECT_SPD + ITERATIVE_SPD + ["lobpcg"]),
    "Pothen/mesh2e1": ("8d56ca273dc3f0dd5dbe9411e2a3ec2fe28a72b309674f272f91951b5a1b9a42", "spd", DIRECT_SPD + ITERATIVE_SPD + ["lobpcg"]),
    "HB/662_bus": ("2b2874313dcbf2bd7d37e5ccd0f47bcebaa9cac84d15d9129b71d831c06516e1", "spd", DIRECT_SPD + ITERATIVE_SPD),
    "HB/1138_bus": ("c746097ff48303b4eeb170cd010283c8eb3d8e8f212132cd91d22228c42c28c2", "spd", DIRECT_SPD + ITERATIVE_SPD),
    "HB/bcsstk08": ("a5315139b8a9baf65a047603f11b4811cdffa72c8d758ff3e525914ac1d40036", "spd", DIRECT_SPD + ITERATIVE_SPD),
    "HB/bcsstk14": ("c991b4801adde149520d18969cf57dc2ed4c1ded7b147f6631f6c9edb2ec84ba", "spd", DIRECT_SPD + ITERATIVE_SPD),
    "HB/west0067": ("da81232d4311970e9a151951f62392d956db80ef002621f85850d41c2cd7e4f8", "general", ["lu"]),
    "HB/gre_115": ("c60a56a0c5275c2ad1e9f4bae4a80270b67a9dc4b362e5d9dc58da58bcb43431", "general", ["lu"]),
    "HB/fs_183_1": ("a95521aa4c3d62601142c5ecd42b1c8884b3234408171732183cb5232c43a84d", "general", ["lu"], 1e-4),
    "HB/orsirr_1": ("b8a2035bb0c2f538014017d40c4644de49d80c40d5381933a6c615f80eb31897", "general", GENERAL),
    "HB/sherman1": ("8730043be0e27ccc45ddeaca3d10a52cf0a4701216ba36cf9c4586a1749cb92b", "general", GENERAL),
    "HB/sherman4": ("2dd9fd2beffbddcc569992d20cd623e6e62c6499443373e00a14982728a84579", "general", GENERAL),
    "HB/orsreg_1": ("0f51a31d3a0ae1e6fbbb8d01bef8a2b88d50dfd4f09f8de8c6f55c3788fc4446", "general", GENERAL),
    "HB/well1033": ("de5ec2ce763df98184f8305c303cd23d7a546b6ec14d695c259e6884beb72f34", "fit", FIT),
    "HB/illc1033": ("e656d1ddaedae54c50f781462d6dc2decd006847b15c7f65676395fcd9700810", "fit", FIT),
}

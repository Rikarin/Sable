"""The git the repository's scripts run works on the repository it is run in,
whatever the environment says. A hook of git's has GIT_DIR and more set for
it, which win over the working directory and `git -C`: a script run by one
would read another repository, and a test that makes one of its own would
commit to the user's.

    sys.path.append(str(<the repository>/tools))
    import git_environment
    git_environment.leave_repository()
"""

import os

# What `git rev-parse --local-env-vars` lists and a quarantine's, but for the
# GIT_CONFIG_* ones, which are settings a user gives: the list of
# GitSource.repositoryVariables (compiler/src/Driver/Packages/Manifest.sb).
VARIABLES = [
    "GIT_ALTERNATE_OBJECT_DIRECTORIES",
    "GIT_COMMON_DIR",
    "GIT_CONFIG",
    "GIT_DIR",
    "GIT_GRAFT_FILE",
    "GIT_IMPLICIT_WORK_TREE",
    "GIT_INDEX_FILE",
    "GIT_INTERNAL_SUPER_PREFIX",
    "GIT_NAMESPACE",
    "GIT_NO_REPLACE_OBJECTS",
    "GIT_OBJECT_DIRECTORY",
    "GIT_PREFIX",
    "GIT_QUARANTINE_PATH",
    "GIT_REPLACE_REF_BASE",
    "GIT_SHALLOW_FILE",
    "GIT_WORK_TREE",
]


def leave_repository():
    """Takes them out of this process's environment, and so out of that of
    each program it starts."""
    for name in VARIABLES:
        os.environ.pop(name, None)

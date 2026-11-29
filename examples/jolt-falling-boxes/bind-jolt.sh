#!/bin/sh
# Binds the part of Jolt Physics this example uses, with `sable bindgen --cpp`:
# writes src/Jolt.sb and native/Jolt.cpp, the shim, from Jolt's own headers,
# compiles the shim, and puts it and Jolt beside it in native/, where build.sb
# tells the link to look. Nothing here is hand-written C++.
#
#   JOLT_SOURCE  Jolt's source: the directory with Jolt/Jolt.h in it
#   JOLT_BUILD   where its CMake build put libJolt.a
#   SABLE        the sable to run (default: sable on the path)
#   CXX          the C++ compiler (default: clang++)
#
# Jolt is built as README.md says; the flags below must be the ones it was
# built with (its compile_commands.json has them), or Jolt stops at
# RegisterTypes with a version mismatch.
set -eu

: "${JOLT_SOURCE:?set JOLT_SOURCE to the directory with Jolt/Jolt.h in it}"
: "${JOLT_BUILD:?set JOLT_BUILD to the directory with libJolt.a}"
SABLE=${SABLE:-sable}
CXX=${CXX:-clang++}
here=$(cd "$(dirname "$0")" && pwd)
flags="-std=c++17 -DJPH_OBJECT_LAYER_BITS=16 -fno-rtti -fno-exceptions"

mkdir -p "$here/native"
# shellcheck disable=SC2086 # the flags are words
"$SABLE" bindgen --cpp --module Jolt -o "$here/src/Jolt.sb" --shim "$here/native/Jolt.cpp" \
    --bind JPH::RegisterDefaultAllocator,JPH::RegisterTypes,JPH::UnregisterTypes,JPH::Factory,JPH::TempAllocator,JPH::TempAllocatorImpl,JPH::JobSystem,JPH::JobSystemSingleThreaded,JPH::PhysicsSystem,JPH::BodyInterface,JPH::BodyID,JPH::BodyCreationSettings,JPH::ShapeSettings,JPH::ConvexShapeSettings,JPH::BoxShapeSettings,JPH::PlaneShapeSettings,JPH::Plane,JPH::Vec3,JPH::Quat,JPH::EMotionType,JPH::EActivation,JPH::EPhysicsUpdateError,JPH::BroadPhaseLayer,JPH::BroadPhaseLayerInterface,JPH::BroadPhaseLayerInterfaceTable,JPH::ObjectVsBroadPhaseLayerFilter,JPH::ObjectVsBroadPhaseLayerFilterTable,JPH::ObjectLayerPairFilter,JPH::ObjectLayerPairFilterTable \
    Jolt/Jolt.h Jolt/RegisterTypes.h Jolt/Core/Factory.h Jolt/Core/TempAllocator.h Jolt/Core/JobSystemSingleThreaded.h \
    Jolt/Physics/PhysicsSystem.h Jolt/Physics/Collision/Shape/BoxShape.h Jolt/Physics/Collision/Shape/PlaneShape.h \
    Jolt/Physics/Collision/BroadPhase/BroadPhaseLayerInterfaceTable.h Jolt/Physics/Collision/BroadPhase/ObjectVsBroadPhaseLayerFilterTable.h \
    Jolt/Physics/Collision/ObjectLayerPairFilterTable.h Jolt/Physics/Body/BodyCreationSettings.h \
    -- -I "$JOLT_SOURCE" $flags

# shellcheck disable=SC2086
"$CXX" $flags -O2 -I "$JOLT_SOURCE" -c "$here/native/Jolt.cpp" -o "$here/native/Jolt.o"
rm -f "$here/native/libjoltshim.a"
ar rcs "$here/native/libjoltshim.a" "$here/native/Jolt.o"
cp "$JOLT_BUILD/libJolt.a" "$here/native/libJolt.a"
echo "Bound Jolt: src/Jolt.sb, native/libjoltshim.a, native/libJolt.a"

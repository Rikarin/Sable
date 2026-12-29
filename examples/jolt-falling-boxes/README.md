# Falling boxes, in Jolt Physics

Three boxes dropped on a floor, simulated by [Jolt Physics](https://github.com/jrouwe/JoltPhysics)
and called from Sable through bindings `sable bindgen --cpp` makes of Jolt's own
headers. The example has no C++ of its own: `bind-jolt.sh` generates
`src/Jolt.sb` and its shim, `native/Jolt.cpp`, and `src/FallingBoxes.sb` is
Jolt's HelloWorld in Sable.

Jolt is not part of Sable, and nothing here downloads it. It was tried with
Jolt v5.7.0 (`JoltPhysics-5.7.0.tar.gz` from the release's tag,
SHA-256 `9a0a405f2375dc4bd9f72486c56e1cbc7794c6a62e42fc48fadea45dfc93dacc`), on
macOS with Apple clang 21.

## Building Jolt

Its static library, without the debug renderer, the profiler and the object
stream, whose defines the shim would then need too:

```sh
cmake -S JoltPhysics-5.7.0/Build -B jolt-build -DCMAKE_BUILD_TYPE=Release \
    -DTARGET_UNIT_TESTS=OFF -DTARGET_HELLO_WORLD=OFF -DTARGET_PERFORMANCE_TEST=OFF \
    -DTARGET_SAMPLES=OFF -DTARGET_VIEWER=OFF -DINTERPROCEDURAL_OPTIMIZATION=OFF \
    -DFLOATING_POINT_EXCEPTIONS_ENABLED=OFF -DDEBUG_RENDERER_IN_DEBUG_AND_RELEASE=OFF \
    -DPROFILER_IN_DEBUG_AND_RELEASE=OFF -DENABLE_OBJECT_STREAM=OFF \
    -DJPH_USE_DX12=OFF -DJPH_USE_VK=OFF -DJPH_USE_MTL=OFF -DJPH_USE_CPU_COMPUTE=OFF
cmake --build jolt-build -j 4
```

Jolt is built with `-fno-exceptions -fno-rtti -DJPH_OBJECT_LAYER_BITS=16`, and
`bind-jolt.sh` reads its headers and compiles the shim with the same: a
build of Jolt with other options needs them there too.

## Binding and running

```sh
JOLT_SOURCE=$PWD/JoltPhysics-5.7.0 JOLT_BUILD=$PWD/jolt-build ./bind-jolt.sh
sable run            # the heights after 300 steps of 1/60 s
sable run -- 60      # after 60
sable test           # they fell, and came to rest on the floor
```

```
box 0: from 4.0 m to 0.47999975 m
box 1: from 5.5 m to 0.47999975 m
box 2: from 7.0 m to 0.47999975 m
every box is at rest
```

`build.sb` links what `bind-jolt.sh` left in `native/`: the shim, Jolt, and the
C++ library. No test of the repository builds this example, as it needs Jolt;
the example's own (`sable test`) holds it where Jolt is.

## What the bindings leave out

`src/Jolt.sb` ends with what of these headers was not bound, and why. For this
example none of it is needed; what Jolt has that the subset does not handle:

- Templates: `Ref<T>`, `Array<T>`, `Result<T>` (so `ShapeSettings::Create`,
  and with it `Shape` itself, is out; a body is made from its settings).
- Subclassing from Sable: a `ContactListener` or a `BroadPhaseLayerInterface`
  of Sable's own. The example uses Jolt's table implementations instead.
- Pointers and references to numbers (out-parameters), function pointers,
  `std::function`, operators, and `Mat44` and the other SIMD types, which are
  bound by handle like any class only when named in `--bind`.

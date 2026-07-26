cmake_minimum_required(VERSION 3.10)
project(xreal_native_capture)

# ============================================================================
# XREAL One Pro Native Capture Plugin (phone IMU only — OPTIONAL, Step 2)
# No MLSDK dependency. Only standard Android NDK libraries.
#
# Build:
#   export ANDROID_NDK=/path/to/ndk
#   mkdir build && cd build
#   cmake .. -DCMAKE_TOOLCHAIN_FILE=$ANDROID_NDK/build/cmake/android.toolchain.cmake \
#            -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-29 -DCMAKE_BUILD_TYPE=Release
#   cmake --build .
#   cp libxreal_native_capture.so ../../Assets/Plugins/Android/arm64-v8a/
# ============================================================================

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(SOURCES src/mlimu.cpp)

add_library(${PROJECT_NAME} SHARED ${SOURCES})
target_include_directories(${PROJECT_NAME} PRIVATE src/)
target_link_libraries(${PROJECT_NAME} android log)

if(CMAKE_BUILD_TYPE STREQUAL "Release")
    set_target_properties(${PROJECT_NAME} PROPERTIES LINK_FLAGS "-s")
endif()

#pragma once

#include <cstdint>

#ifdef __cplusplus
extern "C" {
#endif

/// IMU data structure — matches PhoneImuNative.ImuData in C#
typedef struct {
    float accelX, accelY, accelZ;
    int64_t accelTimestamp;
    uint8_t accelValid;

    float gyroX, gyroY, gyroZ;
    int64_t gyroTimestamp;
    uint8_t gyroValid;

    float magX, magY, magZ;
    int64_t magTimestamp;
    uint8_t magValid;
} ImuData;

int ImuNative_Init(int targetRateHz);
int ImuNative_GetLatest(ImuData* data);
void ImuNative_Shutdown();

#ifdef __cplusplus
}
#endif

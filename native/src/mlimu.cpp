/**
 * mlimu.cpp — Phone IMU capture via Android Sensor API
 *
 * Direct port of the ML2 pipeline's mlimu.cpp. Uses the Android Sensor API
 * (ASensorManager), NOT any proprietary SDK. Works on any Android device.
 * Captures: Accelerometer, Gyroscope, Magnetometer.
 */

#include "mlimu.h"

#include <android/sensor.h>
#include <android/looper.h>
#include <android/log.h>
#include <pthread.h>
#include <string.h>

#define TAG "XRealIMU"
#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, TAG, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, TAG, __VA_ARGS__)

static ASensorManager*    sSensorManager = nullptr;
static ASensorEventQueue* sEventQueue    = nullptr;
static ALooper*           sLooper        = nullptr;

static const ASensor* sAccelSensor = nullptr;
static const ASensor* sGyroSensor  = nullptr;
static const ASensor* sMagSensor   = nullptr;

static pthread_mutex_t sDataMutex = PTHREAD_MUTEX_INITIALIZER;
static ImuData sLatestData;
static bool sHasData = false;

static pthread_t sPollThread;
static volatile bool sRunning = false;

static void* PollThreadFunc(void*)
{
    LOGI("Poll thread started");

    while (sRunning)
    {
        int events;
        ALooper_pollAll(10, nullptr, &events, nullptr);

        ASensorEvent event;
        while (ASensorEventQueue_getEvents(sEventQueue, &event, 1) > 0)
        {
            pthread_mutex_lock(&sDataMutex);

            switch (event.type)
            {
                case ASENSOR_TYPE_ACCELEROMETER:
                    sLatestData.accelX = event.acceleration.x;
                    sLatestData.accelY = event.acceleration.y;
                    sLatestData.accelZ = event.acceleration.z;
                    sLatestData.accelTimestamp = event.timestamp;
                    sLatestData.accelValid = 1;
                    break;

                case ASENSOR_TYPE_GYROSCOPE:
                    sLatestData.gyroX = event.gyro.x;
                    sLatestData.gyroY = event.gyro.y;
                    sLatestData.gyroZ = event.gyro.z;
                    sLatestData.gyroTimestamp = event.timestamp;
                    sLatestData.gyroValid = 1;
                    break;

                case ASENSOR_TYPE_MAGNETIC_FIELD:
                    sLatestData.magX = event.magnetic.x;
                    sLatestData.magY = event.magnetic.y;
                    sLatestData.magZ = event.magnetic.z;
                    sLatestData.magTimestamp = event.timestamp;
                    sLatestData.magValid = 1;
                    break;
            }

            sHasData = true;
            pthread_mutex_unlock(&sDataMutex);
        }
    }

    LOGI("Poll thread exiting");
    return nullptr;
}

extern "C" {

int ImuNative_Init(int targetRateHz)
{
    LOGI("Init with target rate %d Hz", targetRateHz);

    sSensorManager = ASensorManager_getInstanceForPackage(nullptr);
    if (!sSensorManager) { LOGE("Failed to get ASensorManager"); return -1; }

    sAccelSensor = ASensorManager_getDefaultSensor(sSensorManager, ASENSOR_TYPE_ACCELEROMETER);
    sGyroSensor  = ASensorManager_getDefaultSensor(sSensorManager, ASENSOR_TYPE_GYROSCOPE);
    sMagSensor   = ASensorManager_getDefaultSensor(sSensorManager, ASENSOR_TYPE_MAGNETIC_FIELD);

    if (!sAccelSensor && !sGyroSensor) { LOGE("No accel/gyro available"); return -2; }

    sLooper = ALooper_prepare(ALOOPER_PREPARE_ALLOW_NON_CALLBACKS);
    sEventQueue = ASensorManager_createEventQueue(sSensorManager, sLooper, 0, nullptr, nullptr);
    if (!sEventQueue) { LOGE("Failed to create event queue"); return -3; }

    int periodUs = 1000000 / targetRateHz;

    if (sAccelSensor)
    {
        ASensorEventQueue_enableSensor(sEventQueue, sAccelSensor);
        ASensorEventQueue_setEventRate(sEventQueue, sAccelSensor, periodUs);
    }
    if (sGyroSensor)
    {
        ASensorEventQueue_enableSensor(sEventQueue, sGyroSensor);
        ASensorEventQueue_setEventRate(sEventQueue, sGyroSensor, periodUs);
    }
    if (sMagSensor)
    {
        ASensorEventQueue_enableSensor(sEventQueue, sMagSensor);
        int magPeriodUs = (targetRateHz > 100) ? 10000 : periodUs;
        ASensorEventQueue_setEventRate(sEventQueue, sMagSensor, magPeriodUs);
    }

    memset(&sLatestData, 0, sizeof(sLatestData));
    sHasData = false;

    sRunning = true;
    pthread_create(&sPollThread, nullptr, PollThreadFunc, nullptr);

    LOGI("Init complete");
    return 0;
}

int ImuNative_GetLatest(ImuData* data)
{
    if (!data) return -1;

    pthread_mutex_lock(&sDataMutex);
    if (!sHasData) { pthread_mutex_unlock(&sDataMutex); return -1; }
    *data = sLatestData;
    pthread_mutex_unlock(&sDataMutex);

    return 0;
}

void ImuNative_Shutdown()
{
    LOGI("Shutdown");

    sRunning = false;
    pthread_join(sPollThread, nullptr);

    if (sEventQueue)
    {
        if (sAccelSensor) ASensorEventQueue_disableSensor(sEventQueue, sAccelSensor);
        if (sGyroSensor)  ASensorEventQueue_disableSensor(sEventQueue, sGyroSensor);
        if (sMagSensor)   ASensorEventQueue_disableSensor(sEventQueue, sMagSensor);

        ASensorManager_destroyEventQueue(sSensorManager, sEventQueue);
        sEventQueue = nullptr;
    }

    sHasData = false;
    LOGI("Shutdown complete");
}

} // extern "C"

// Please note that this will only work on Unity 5.2 or higher.

#include "AudioPluginUtil.h"
#include "SpatializerDSP.h"
#include "SpatializerParameters.h"
#include <atomic>
#include <limits>
#include <memory>
#include <new>
#include <thread>

namespace Spatializer
{
    constexpr unsigned int kDistanceAttenuationFlagApiVersion = 0x010400;
    constexpr int kProbeSlotCount = 8;
    constexpr int kMaxGridSide = 9;
    constexpr int kMaxProbePoints = 2048;
    constexpr unsigned int kMaxProbeFrames = 4096;
    constexpr unsigned int kProbeHistoryFrames = 512;

    struct ProbeHistory
    {
        float samples[kProbeHistoryFrames]{};
        unsigned int next = 0;
        unsigned int frames = 0;

        void Push(float mono)
        {
            samples[next] = mono;
            next = (next + 1) % kProbeHistoryFrames;
            if (frames < kProbeHistoryFrames)
                ++frames;
        }
    };

    struct ProbeFrame
    {
        SpatializerDSP::StereoFrame input;
        float blend;
        float gain;
    };

    struct ProbeBlock
    {
        SpatializerDSP::Position source;
        float worldToListener[9];
        unsigned int frames;
        std::uint32_t revision;
        bool airAbsorption;
        SpatializerDSP::Atmosphere atmosphere;
        float sampleRate;
        ProbeHistory history;
        ProbeFrame samples[kMaxProbeFrames];
    };

    struct ProbeSlot
    {
        std::atomic_flag lock = ATOMIC_FLAG_INIT;
        unsigned int generation = 0;
        int token = 0;
        ProbeBlock block{};
    };

    static ProbeSlot probeSlots[kProbeSlotCount];

    static ProbeSlot* TryLockProbe(int token)
    {
        if (token <= 0 || token > MaxProbeToken)
            return nullptr;
        ProbeSlot& slot = probeSlots[(token - 1) % kProbeSlotCount];
        if (slot.lock.test_and_set(std::memory_order_acquire))
            return nullptr;
        if (slot.token == token)
            return &slot;
        slot.lock.clear(std::memory_order_release);
        return nullptr;
    }

    static bool CopyProbeBlock(int token, std::uint32_t revision, ProbeBlock& block)
    {
        ProbeSlot* slot = TryLockProbe(token);
        if (slot == nullptr)
            return false;
        const bool fresh = slot->block.frames != 0 && slot->block.revision != revision;
        if (fresh)
        {
            block.frames = slot->block.frames;
            block.revision = slot->block.revision;
            block.source = slot->block.source;
            block.airAbsorption = slot->block.airAbsorption;
            block.atmosphere = slot->block.atmosphere;
            block.sampleRate = slot->block.sampleRate;
            block.history = slot->block.history;
            memcpy(block.worldToListener, slot->block.worldToListener, sizeof(block.worldToListener));
            memcpy(block.samples, slot->block.samples, block.frames * sizeof(ProbeFrame));
        }
        slot->lock.clear(std::memory_order_release);
        return fresh;
    }

    // Single shared snapshot: listener-local x/y/z, azimuth/elevation in degrees.
    // Retains the last published values until the native library is unloaded.
    static float currentSpatialization[5] = { 0 };
    static bool hasCurrentSpatialization = false;
    static std::atomic_flag spatializationLock = ATOMIC_FLAG_INIT;

    static void StoreCurrentSpatialization(float x, float y, float z, float azimuth, float elevation)
    {
        // Never wait on the audio thread. Skip this update if a reader is copying.
        if (spatializationLock.test_and_set(std::memory_order_acquire))
            return;

        currentSpatialization[0] = x;
        currentSpatialization[1] = y;
        currentSpatialization[2] = z;
        currentSpatialization[3] = azimuth;
        currentSpatialization[4] = elevation;
        hasCurrentSpatialization = true;
        spatializationLock.clear(std::memory_order_release);
    }

    struct EffectData
    {
        std::atomic<float> p[P_NUM];
        std::atomic<float> legacyDistanceGain{ 1.0f };
        std::atomic<float> preOcclusionPower{ 0.0f };
        SpatializerDSP::FourBandProcessor multiband;
        SpatializerDSP::AirAbsorptionResponse airResponse;
        SpatializerDSP::AirAbsorptionFilter airAbsorption;
        SpatializerDSP::OcclusionFilter occlusion;
        SpatializerDSP::MotionInterpolator motion;
        ProbeHistory probeHistory;
        float probeHistoryRate = 0.0f;
        UInt64 nextDspTick;
        bool hasDspTick;

        EffectData() : nextDspTick(0), hasDspTick(false) {}
        void Reset()
        {
            multiband.Reset();
            airAbsorption.Reset();
            occlusion.Reset();
            motion.Reset();
            preOcclusionPower.store(0.0f, std::memory_order_relaxed);
            probeHistory.frames = 0;
            hasDspTick = false;
        }
    };

    // 다른 EffectModel에서도 사용하기 위해 연산된 값을 지역 변수에서 구조체 형태로 설계 변경
    struct SpatialGeometry
    {
        float x, y, z;
        float horizontalDistance;
        float azimuthDegrees;
        float elevationDegrees;
    };

    struct StereoGains // Equal-Power Panning을 위한 좌우 계수
    {
        float left;
        float right;
    };

    static SpatialGeometry GeometryCalc(const UnityAudioSpatializerData& spatializer)
    {
        const float* m = spatializer.listenermatrix;
        const float* s = spatializer.sourcematrix;
        const float px = s[12], py = s[13], pz = s[14];
        const float kRad2Deg = 180.0f / AudioPluginUtil::kPI;

        SpatialGeometry geometry;
        geometry.x = m[0] * px + m[4] * py + m[8] * pz + m[12];
        geometry.y = m[1] * px + m[5] * py + m[9] * pz + m[13];
        geometry.z = m[2] * px + m[6] * py + m[10] * pz + m[14];
        geometry.horizontalDistance = sqrtf(geometry.x * geometry.x + geometry.z * geometry.z);

        float azimuth = 0.0f;
        if (geometry.horizontalDistance > 1.0e-6f)
        {
            azimuth = atan2f(geometry.x, geometry.z);
            if (azimuth < 0.0f)
                azimuth += 2.0f * AudioPluginUtil::kPI;
        }
        geometry.azimuthDegrees = AudioPluginUtil::FastClip(azimuth * kRad2Deg, 0.0f, 360.0f);
        geometry.elevationDegrees = atan2f(geometry.y, geometry.horizontalDistance) * kRad2Deg;
        return geometry;
    }

    static float CalculatePan(float x, float horizontalDistance)
    {
        // 수평 거리가 없는 수직 상태의 음원의 경우 0으로 정규화
        if (horizontalDistance <= 1.0e-6f)
            return 0.0f;
        return AudioPluginUtil::FastClip(x / horizontalDistance, -1.0f, 1.0f);
    }

    static StereoGains CalculateEqualPowerGains(float pan)
    {
        // 계산식의 한계로 양 극단의 경우를 별도 조건문 처리
        if (pan <= -1.0f)
        {
            const StereoGains gains = { 1.0f, 0.0f };
            return gains;
        }
        if (pan >= 1.0f)
        {
            const StereoGains gains = { 0.0f, 1.0f };
            return gains;
        }

        const float angle = (pan + 1.0f) * AudioPluginUtil::kPI * 0.25f;
        const StereoGains gains = { cosf(angle), sinf(angle) };
        return gains;
    }

    static float MonoForPanning(const SpatializerDSP::StereoFrame& input)
    {
        return 0.5f * (input.left + input.right);
    }

    static SpatializerDSP::StereoFrame RenderStereoFrame(const SpatializerDSP::StereoFrame& input,
        float mono, const StereoGains& pan, float blend, float gain, float distanceGain)
    {
        const float dryMix = 1.0f - blend;
        const float pannedLeft = mono * pan.left;
        const float pannedRight = mono * pan.right;
        const float mixedLeft = (input.left * dryMix + pannedLeft * blend) * gain;
        const float mixedRight = (input.right * dryMix + pannedRight * blend) * gain;
        const float attenuation = dryMix + blend * distanceGain;
        return { mixedLeft * attenuation, mixedRight * attenuation };
    }

    static void RenderPanningBlock(const float* input, float* output, unsigned int frames,
        SpatializerDSP::MotionInterpolator& motion)
    {
        const auto movingFrames = (std::min)(frames, static_cast<unsigned int>(motion.RemainingSamples()));
        float previousPan = 2.0f;
        StereoGains gains{ 0.0f, 0.0f };
        for (unsigned int n = 0; n < movingFrames; ++n)
        {
            const auto controls = motion.Next();
            if (controls.pan != previousPan)
            {
                gains = CalculateEqualPowerGains(controls.pan);
                previousPan = controls.pan;
            }
            const SpatializerDSP::StereoFrame frame{ input[2 * n], input[2 * n + 1] };
            const auto mixed = RenderStereoFrame(frame, MonoForPanning(frame), gains,
                controls.blend, controls.gain, controls.distanceGain);
            output[2 * n] = mixed.left;
            output[2 * n + 1] = mixed.right;
        }

        // After all ramps settle, use the same controls for the rest of the block.
        const auto controls = motion.Current();
        if (controls.pan != previousPan)
            gains = CalculateEqualPowerGains(controls.pan);
        for (unsigned int n = movingFrames; n < frames; ++n)
        {
            const SpatializerDSP::StereoFrame frame{ input[2 * n], input[2 * n + 1] };
            const auto mixed = RenderStereoFrame(frame, MonoForPanning(frame), gains,
                controls.blend, controls.gain, controls.distanceGain);
            output[2 * n] = mixed.left;
            output[2 * n + 1] = mixed.right;
        }
    }

    inline bool IsHostCompatible(UnityAudioEffectState* state)
    {
        // Somewhat convoluted error checking here because hostapiversion is only supported from SDK version 1.03 (i.e. Unity 5.2) and onwards.
        // Since we are only checking for version 0x010300 here, we can't use newer fields in the UnityAudioSpatializerData struct, such as minDistance and maxDistance.
        return
            state->structsize >= sizeof(UnityAudioEffectState) &&
            state->hostapiversion >= 0x010300;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK ResetCallback(UnityAudioEffectState* state);

    int InternalRegisterEffectDefinition(UnityAudioEffectDefinition& definition)
    {
        int numparams = P_NUM;
        definition.paramdefs = new UnityAudioParameterDefinition[numparams];
        for (int i = 0; i < P_NUM; ++i)
        {
            const ParameterDefinition& p = Parameters[i];
            AudioPluginUtil::RegisterParameter(definition, p.name, p.unit, p.minimum, p.maximum, p.initial, 1, 1, i, p.description);
        }
        definition.flags |= UnityAudioEffectDefinitionFlags_IsSpatializer |
            UnityAudioEffectDefinitionFlags_AppliesDistanceAttenuation;
        definition.reset = ResetCallback;
        return numparams;
    }

    static float FreeFieldDistanceGain(double distance)
    {
        // One Unity unit is one meter. Sample amplitude follows sound pressure (1/r).
        return distance > ReferenceDistanceMeters ? static_cast<float>(ReferenceDistanceMeters / distance) : 1.0f;
    }

    static double AirPathMeters(double distance)
    {
        return distance > ReferenceDistanceMeters ? distance - ReferenceDistanceMeters : 0.0;
    }

    // Receivers share the source block. Cache the filtered direct signal at one-meter
    // air-path intervals for each wall state, before distance gain and panning.
    class ProbePathCache
    {
    public:
        struct Signal
        {
            const float* nearer;
            const float* farther;
            float fraction;
        };

        struct Filter
        {
            SpatializerDSP::AirAbsorptionFilter air;
            SpatializerDSP::OcclusionFilter wall;
            float wallMix = 0.0f;

            float Process(float input)
            {
                return wall.Process(air.Process(input), wallMix);
            }
        };

        explicit ProbePathCache(const ProbeBlock& sourceBlock, bool hasOccludedPoints = false)
            : block(sourceBlock), openPaths(block.airAbsorption ? block.frames : 0),
              blockedPaths(hasOccludedPoints ? block.frames : 0)
        {
            if (block.airAbsorption)
                response.Configure(block.sampleRate, block.atmosphere);
        }

        Signal At(double path, bool occluded)
        {
            DistanceCache& cache = occluded ? blockedPaths : openPaths;
            if (!cache.samples || (!occluded && path <= 0.0) || path >= (std::numeric_limits<int>::max)())
                return {};
            const int wholeMeters = static_cast<int>(path);
            const float fraction = static_cast<float>(path - wholeMeters);
            return { AtWholeMeter(cache, wholeMeters, occluded),
                fraction > 0.0f ? AtWholeMeter(cache, wholeMeters + 1, occluded) : nullptr, fraction };
        }

        void Prepare(Filter& filter, double path, bool occluded) const
        {
            if (path > 0.0)
                filter.air.Configure(path, response, 0.0f);
            if (occluded)
            {
                filter.wall.Configure(block.sampleRate, 0.0f);
                filter.wallMix = 1.0f;
            }
            const ProbeHistory& history = block.history;
            unsigned int index = (history.next + kProbeHistoryFrames - history.frames) % kProbeHistoryFrames;
            for (unsigned int n = 0; n < history.frames; ++n)
            {
                filter.Process(history.samples[index]);
                index = (index + 1) % kProbeHistoryFrames;
            }
        }

    private:
        static constexpr int kSlots = 128;

        struct DistanceCache
        {
            explicit DistanceCache(unsigned int frames)
                : samples(frames > 0 ? new (std::nothrow) float[kSlots * frames] : nullptr)
            {
                for (int& key : keys)
                    key = -1;
            }

            std::unique_ptr<float[]> samples;
            int keys[kSlots];
        };

        const float* AtWholeMeter(DistanceCache& cache, int path, bool occluded) const
        {
            const int slot = path % kSlots;
            float* output = cache.samples.get() + slot * block.frames;
            if (cache.keys[slot] != path)
            {
                Filter filter;
                if (path > 0 || occluded)
                    Prepare(filter, path, occluded);
                for (unsigned int n = 0; n < block.frames; ++n)
                    output[n] = filter.Process(MonoForPanning(block.samples[n].input));
                cache.keys[slot] = path;
            }
            return output;
        }

        const ProbeBlock& block;
        SpatializerDSP::AirAbsorptionResponse response;
        DistanceCache openPaths, blockedPaths;
    };

    static float MeasureProbePower(const ProbeBlock& block, ProbePathCache& pathCache,
        float offsetX, float offsetY, float offsetZ, bool occluded = false)
    {
        // A virtual receiver faces the same direction as the active listener.
        const float* m = block.worldToListener;
        const float x = -(m[0] * offsetX + m[1] * offsetY + m[2] * offsetZ);
        const float y = -(m[3] * offsetX + m[4] * offsetY + m[5] * offsetZ);
        const float z = -(m[6] * offsetX + m[7] * offsetY + m[8] * offsetZ);
        const StereoGains pan = CalculateEqualPowerGains(CalculatePan(x, sqrtf(x * x + z * z)));
        const double xd = x, yd = y, zd = z;
        const double distance = std::sqrt(xd * xd + yd * yd + zd * zd);
        const float distanceGain = FreeFieldDistanceGain(distance);
        const double path = block.airAbsorption ? AirPathMeters(distance) : 0.0;
        const auto filtered = pathCache.At(path, occluded);
        ProbePathCache::Filter fallback;
        if (filtered.nearer == nullptr && (path > 0.0 || occluded))
            pathCache.Prepare(fallback, path, occluded);

        double sum = 0.0;
        for (unsigned int n = 0; n < block.frames; ++n)
        {
            const ProbeFrame& frame = block.samples[n];
            float mono = filtered.nearer ? filtered.nearer[n] : fallback.Process(MonoForPanning(frame.input));
            if (filtered.farther)
                mono += (filtered.farther[n] - mono) * filtered.fraction;
            const SpatializerDSP::StereoFrame output =
                RenderStereoFrame(frame.input, mono, pan, frame.blend, frame.gain, distanceGain);
            const double left = output.left, right = output.right;
            sum += left * left + right * right;
        }
        const float power = static_cast<float>(sum / (2.0 * block.frames));
        return SpatializerDSP::IsFinite(power) ? power : 0.0f;
    }

    static UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK DistanceAttenuationCallback(UnityAudioEffectState* state, float distanceIn, float attenuationIn, float* attenuationOut)
    {
        EffectData* data = state->GetEffectData<EffectData>();
        const float legacyGain =
            data->p[P_AUDIOSRCATTN].load(std::memory_order_relaxed) * attenuationIn +
            data->p[P_FIXEDVOLUME].load(std::memory_order_relaxed) +
            data->p[P_CUSTOMFALLOFF].load(std::memory_order_relaxed) * (1.0f / AudioPluginUtil::FastMax(1.0f, distanceIn));
        data->legacyDistanceGain.store(SpatializerDSP::IsFinite(legacyGain) ? legacyGain : 0.0f, std::memory_order_relaxed);

        // With AppliesDistanceAttenuation, Unity uses this value for audibility, while DSP applies the gain.
        *attenuationOut = legacyGain;
        if (data->p[P_FREE_FIELD_ATTENUATION].load(std::memory_order_relaxed) >= 0.5f)
        {
            *attenuationOut = SpatializerDSP::IsFinite(distanceIn) && distanceIn >= 0.0f
                ? FreeFieldDistanceGain(distanceIn)
                : (SpatializerDSP::IsFinite(attenuationIn) ? SpatializerDSP::Clamp(attenuationIn, 0.0f, 1.0f) : 0.0f);
        }
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK CreateCallback(UnityAudioEffectState* state)
    {
        EffectData* effectdata = new EffectData;
        state->effectdata = effectdata;
        for (int i = 0; i < P_NUM; ++i)
            effectdata->p[i].store(Parameters[i].initial, std::memory_order_relaxed);
        if (IsHostCompatible(state) && state->spatializerdata != NULL)
            state->spatializerdata->distanceattenuationcallback = DistanceAttenuationCallback;
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK ResetCallback(UnityAudioEffectState* state)
    {
        state->GetEffectData<EffectData>()->Reset();
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK ReleaseCallback(UnityAudioEffectState* state)
    {
        EffectData* data = state->GetEffectData<EffectData>();
        delete data;
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK SetFloatParameterCallback(UnityAudioEffectState* state, int index, float value)
    {
        EffectData* data = state->GetEffectData<EffectData>();
        if (index < 0 || index >= P_NUM)
            return UNITY_AUDIODSP_ERR_UNSUPPORTED;
        if (index == P_PRE_OCCLUSION_POWER || !SpatializerDSP::IsFinite(value))
            return UNITY_AUDIODSP_ERR_UNSUPPORTED;
        value = SpatializerDSP::Clamp(value, Parameters[index].minimum, Parameters[index].maximum);
        data->p[index].store(value, std::memory_order_relaxed);
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK GetFloatParameterCallback(UnityAudioEffectState* state, int index, float* value, char *valuestr)
    {
        EffectData* data = state->GetEffectData<EffectData>();
        if (index < 0 || index >= P_NUM)
            return UNITY_AUDIODSP_ERR_UNSUPPORTED;
        if (value != NULL)
            *value = index == P_PRE_OCCLUSION_POWER ? data->preOcclusionPower.load(std::memory_order_relaxed)
                : data->p[index].load(std::memory_order_relaxed);
        if (valuestr != NULL)
            valuestr[0] = 0;
        return UNITY_AUDIODSP_OK;
    }

    int UNITY_AUDIODSP_CALLBACK GetFloatBufferCallback(UnityAudioEffectState* state, const char* name, float* buffer, int numsamples)
    {
        return UNITY_AUDIODSP_OK;
    }

    UNITY_AUDIODSP_RESULT UNITY_AUDIODSP_CALLBACK ProcessCallback(UnityAudioEffectState* state, float* inbuffer, float* outbuffer, unsigned int length, int inchannels, int outchannels)
    {
        if (length == 0) return UNITY_AUDIODSP_OK;
        EffectData* data = state->GetEffectData<EffectData>();
        const bool hasSpatializer = IsHostCompatible(state) && state->spatializerdata != NULL;
        const bool isStereo = inchannels == 2 && outchannels == 2;
        const bool appliesDistanceGain = hasSpatializer && state->hostapiversion >= kDistanceAttenuationFlagApiVersion;
        const SpatialGeometry geometry = hasSpatializer ? GeometryCalc(*state->spatializerdata) : SpatialGeometry{};
        if (!hasSpatializer || (!isStereo && !appliesDistanceGain) ||
            !SpatializerDSP::IsFinite(geometry.x) || !SpatializerDSP::IsFinite(geometry.y) ||
            !SpatializerDSP::IsFinite(geometry.z) || !SpatializerDSP::IsFinite(state->spatializerdata->spatialblend))
        {
            data->Reset();
            for (unsigned int n = 0; n < length; ++n)
                for (int c = 0; c < outchannels; ++c)
                    outbuffer[n * outchannels + c] = c < inchannels ? inbuffer[n * inchannels + c] : 0.0f;
            return UNITY_AUDIODSP_OK;
        }

        // 음원이 가상화되거나 멈춘 뒤 재개될 때 오래된 위치 / 필터 잔향 재사용을 막는 부분
        if (data->hasDspTick && state->currdsptick != data->nextDspTick)
            data->Reset();
        data->nextDspTick = state->currdsptick + length;
        data->hasDspTick = true;

        float parameters[P_NUM];
        for (int i = 0; i < P_NUM; ++i)
            parameters[i] = data->p[i].load(std::memory_order_relaxed);
        const float sampleRate = state->samplerate >= 1000 ? static_cast<float>(state->samplerate) : 48000.0f;
        StoreCurrentSpatialization(geometry.x, geometry.y, geometry.z, geometry.azimuthDegrees, geometry.elevationDegrees);

        const bool freeField = parameters[P_FREE_FIELD_ATTENUATION] >= 0.5f;
        const bool airEnabled = isStereo && parameters[P_AIR_ABSORPTION] >= 0.5f;
        double distance = 0.0;
        if (freeField || airEnabled)
        {
            const double x = geometry.x, y = geometry.y, z = geometry.z;
            distance = std::sqrt(x * x + y * y + z * z);
        }
        float distanceGain = 1.0f;
        // Hosts predating the flag still apply the callback's distance gain themselves.
        if (appliesDistanceGain)
        {
            if (freeField)
                distanceGain = FreeFieldDistanceGain(distance);
            else
                distanceGain = data->legacyDistanceGain.load(std::memory_order_relaxed);
        }

        const SpatializerDSP::Position position = { geometry.x, geometry.y, geometry.z };
        const SpatializerDSP::SpatialControls target = {
            CalculatePan(geometry.x, geometry.horizontalDistance),
            SpatializerDSP::Clamp(state->spatializerdata->spatialblend, 0.0f, 1.0f),
            parameters[P_GAIN],
            distanceGain
        };
        data->motion.Configure(position, target, sampleRate, parameters[P_MOTION_SMOOTHING_MS]);
        const bool measureLevel = parameters[P_OCCLUSION] >= 0.0f;
        data->occlusion.Configure(sampleRate, parameters[P_OCCLUSION]);
        double powerSum = 0.0;

        if (!isStereo)
        {
            data->multiband.Reset();
            data->airAbsorption.Reset();
            data->probeHistory.frames = 0;
            // Modern hosts delegate attenuation even when the stereo effects are bypassed.
            for (unsigned int n = 0; n < length; ++n)
            {
                const SpatializerDSP::SpatialControls controls = data->motion.Next();
                const float attenuation = (1.0f - controls.blend) + controls.blend * controls.distanceGain;
                const float occlusionAmount = controls.blend * data->occlusion.NextAmount();
                for (int c = 0; c < outchannels; ++c)
                {
                    const float dry = c < inchannels ? inbuffer[n * inchannels + c] * attenuation : 0.0f;
                    if (measureLevel)
                        powerSum += static_cast<double>(dry) * dry;
                    outbuffer[n * outchannels + c] = data->occlusion.Process(dry, occlusionAmount, c);
                }
            }
            const float power = outchannels > 0 ? static_cast<float>(powerSum / (length * static_cast<double>(outchannels))) : 0.0f;
            data->preOcclusionPower.store(SpatializerDSP::IsFinite(power) ? power : 0.0f, std::memory_order_relaxed);
            return UNITY_AUDIODSP_OK;
        }

        SpatializerDSP::BandSettings bands[SpatializerDSP::BandCount];
        for (int b = 0; b < SpatializerDSP::BandCount; ++b)
            bands[b] = { parameters[P_BAND_GAIN_LOW + b], parameters[P_BAND_DRIVE_LOW + b], parameters[P_BAND_WET_LOW + b] };
        data->multiband.Configure(sampleRate, &parameters[P_CROSSOVER_LOW], parameters[P_MULTIBAND] >= 0.5f, bands);
        const SpatializerDSP::Atmosphere atmosphere{ parameters[P_AIR_PRESSURE],
            parameters[P_AIR_TEMPERATURE], parameters[P_AIR_HUMIDITY] };
        data->airResponse.Configure(sampleRate, atmosphere);
        data->airAbsorption.Configure(airEnabled ? AirPathMeters(distance) : 0.0, data->airResponse,
            parameters[P_MOTION_SMOOTHING_MS]);

        ProbeSlot* capture = nullptr;
        const int probeToken = appliesDistanceGain && freeField ? static_cast<int>(parameters[P_PROBE_TOKEN]) : 0;
        if (probeToken != 0)
            capture = TryLockProbe(probeToken);
        const bool keepProbeHistory = probeToken != 0;
        if (!keepProbeHistory || data->probeHistoryRate != sampleRate)
            data->probeHistory.frames = 0;
        data->probeHistoryRate = sampleRate;
        if (!keepProbeHistory && !measureLevel && data->airAbsorption.IsBypassed() &&
            data->occlusion.IsBypassed() && data->multiband.BypassBlock())
        {
            RenderPanningBlock(inbuffer, outbuffer, length, data->motion);
            data->preOcclusionPower.store(0.0f, std::memory_order_relaxed);
            return UNITY_AUDIODSP_OK;
        }
        // Keep the newest frames if an unusually large host block exceeds the capture buffer.
        const unsigned int firstCapturedFrame = length > kMaxProbeFrames ? length - kMaxProbeFrames : 0;

        float previousPan = 2.0f; // 첫 샘플에서 반드시 좌우 계수를 계산하도록 유효 범위 밖의 값으로 시작
        StereoGains panGains = { 0, 0 };
        for (unsigned int n = 0; n < length; ++n)
        {
            const SpatializerDSP::StereoFrame input = { inbuffer[n * 2], inbuffer[n * 2 + 1] };
            const SpatializerDSP::StereoFrame processed = data->multiband.Process(input);
            const SpatializerDSP::SpatialControls controls = data->motion.Next();
            if (controls.pan != previousPan)
            {
                panGains = CalculateEqualPowerGains(controls.pan);
                previousPan = controls.pan;
            }
            const float mono = MonoForPanning(processed);
            const float direct = data->airAbsorption.Process(mono);
            const float occlusionAmount = data->occlusion.NextAmount();
            const float audible = data->occlusion.Process(direct, occlusionAmount);
            SpatializerDSP::StereoFrame output = RenderStereoFrame(processed, audible, panGains,
                controls.blend, controls.gain, controls.distanceGain);
            if (measureLevel)
            {
                const auto dry = occlusionAmount > 0.0f ? RenderStereoFrame(processed, direct, panGains,
                    controls.blend, controls.gain, controls.distanceGain) : output;
                powerSum += static_cast<double>(dry.left) * dry.left + static_cast<double>(dry.right) * dry.right;
            }
            outbuffer[n * 2] = output.left;
            outbuffer[n * 2 + 1] = output.right;
            if (capture != nullptr && n >= firstCapturedFrame)
            {
                if (n == firstCapturedFrame)
                    capture->block.history = data->probeHistory;
                capture->block.samples[n - firstCapturedFrame] = { processed, controls.blend, controls.gain };
            }
            if (keepProbeHistory)
                data->probeHistory.Push(mono);
        }
        const float power = static_cast<float>(powerSum / (2.0 * length));
        data->preOcclusionPower.store(SpatializerDSP::IsFinite(power) ? power : 0.0f, std::memory_order_relaxed);
        if (capture != nullptr)
        {
            const auto& spatializer = *state->spatializerdata;
            const float* m = spatializer.listenermatrix;
            const float* s = spatializer.sourcematrix;
            ProbeBlock& block = capture->block;
            block.airAbsorption = airEnabled;
            block.atmosphere = atmosphere;
            block.sampleRate = sampleRate;
            block.source = { s[12], s[13], s[14] };
            const float rotation[] = { m[0], m[4], m[8], m[1], m[5], m[9], m[2], m[6], m[10] };
            memcpy(block.worldToListener, rotation, sizeof(rotation));
            block.frames = length - firstCapturedFrame;
            if (++block.revision == 0)
                ++block.revision;
            capture->lock.clear(std::memory_order_release);
        }

        return UNITY_AUDIODSP_OK;
    }
}

// C ABI for C#/DllImport (CallingConvention.Cdecl).
// values must point to at least five floats; extra elements are left unchanged.
// Order: listener-local x, y, z, azimuth (degrees), elevation (degrees).
// Returns 1 on success, 0 before the first snapshot or while busy, -1 for invalid arguments.
// On 0/-1 the caller's buffer is unchanged. Multiple sources share the latest snapshot.
extern "C" UNITY_AUDIODSP_EXPORT_API int Spatializer_GetCurrentSpatialization(float* values, int count)
{
    if (values == NULL || count < 5)
        return -1;
    if (Spatializer::spatializationLock.test_and_set(std::memory_order_acquire))
        return 0;

    const int result = Spatializer::hasCurrentSpatialization ? 1 : 0;
    if (result == 1)
        memcpy(values, Spatializer::currentSpatialization, sizeof(Spatializer::currentSpatialization));

    Spatializer::spatializationLock.clear(std::memory_order_release);
    return result;
}

// Tokens prevent an old audio instance from publishing to a recycled slot.
extern "C" UNITY_AUDIODSP_EXPORT_API int Spatializer_CreateLevelProbe()
{
    using namespace Spatializer;
    for (int i = 0; i < kProbeSlotCount; ++i)
    {
        ProbeSlot& slot = probeSlots[i];
        if (slot.lock.test_and_set(std::memory_order_acquire))
            continue;
        if (slot.token == 0)
        {
            const auto generations = MaxProbeToken / kProbeSlotCount;
            slot.generation = slot.generation % generations + 1;
            const int token = static_cast<int>(slot.generation - 1) * kProbeSlotCount + i + 1;
            slot.token = token;
            slot.block.frames = 0;
            slot.block.revision = 0;
            slot.lock.clear(std::memory_order_release);
            return token;
        }
        slot.lock.clear(std::memory_order_release);
    }
    return 0;
}

extern "C" UNITY_AUDIODSP_EXPORT_API void Spatializer_DestroyLevelProbe(int token)
{
    using namespace Spatializer;
    if (token <= 0 || token > MaxProbeToken)
        return;
    ProbeSlot& slot = probeSlots[(token - 1) % kProbeSlotCount];
    // Only the control thread destroys probes. The audio thread always uses try-lock.
    while (slot.lock.test_and_set(std::memory_order_acquire))
        std::this_thread::yield();
    if (slot.token == token)
        slot.token = 0;
    slot.lock.clear(std::memory_order_release);
}

// Grid order is x-fastest, then y, then z. Values are output mean-square powers.
// Returns 1 for a new block, 0 for no new block or a busy slot, -1 for invalid arguments.
extern "C" UNITY_AUDIODSP_EXPORT_API int Spatializer_ReadLevelProbeGrid(int token, std::uint32_t* revision,
    int side, float radius, float* sourceXYZ, float* powers, int capacity)
{
    using namespace Spatializer;
    if (revision == nullptr || sourceXYZ == nullptr || powers == nullptr ||
        side < 2 || side > kMaxGridSide || capacity < side * side * side ||
        !SpatializerDSP::IsFinite(radius) || radius <= 0.0f)
        return -1;
    ProbeBlock block;
    if (!CopyProbeBlock(token, *revision, block))
        return 0;

    ProbePathCache pathCache(block);
    const float step = 2.0f * radius / (side - 1);
    int index = 0;
    for (int z = 0; z < side; ++z)
        for (int y = 0; y < side; ++y)
            for (int x = 0; x < side; ++x)
                powers[index++] = MeasureProbePower(block, pathCache, x * step - radius, y * step - radius, z * step - radius);
    sourceXYZ[0] = block.source.x;
    sourceXYZ[1] = block.source.y;
    sourceXYZ[2] = block.source.z;
    *revision = block.revision;
    return 1;
}

static int ReadLevelProbePoints(int token, std::uint32_t* revision,
    const float* positions, const std::uint8_t* blocked, float* powers, int count)
{
    using namespace Spatializer;
    if (revision == nullptr || positions == nullptr || powers == nullptr || count < 1 || count > kMaxProbePoints)
        return -1;

    ProbeBlock block;
    if (!CopyProbeBlock(token, *revision, block))
        return 0;

    ProbePathCache pathCache(block, blocked != nullptr);
    for (int i = 0; i < count; ++i)
    {
        const float* point = positions + i * 3;
        powers[i] = MeasureProbePower(block, pathCache, point[0] - block.source.x,
            point[1] - block.source.y, point[2] - block.source.z, blocked != nullptr && blocked[i] != 0);
    }
    *revision = block.revision;
    return 1;
}

// Positions are tightly packed world-space XYZ triples. The caller picks the sampled region.
extern "C" UNITY_AUDIODSP_EXPORT_API int Spatializer_ReadLevelProbePoints(int token, std::uint32_t* revision,
    const float* positions, float* powers, int count)
{
    return ReadLevelProbePoints(token, revision, positions, nullptr, powers, count);
}

// Each point has a wall flag (0 = clear, 1 = transmitted). A null mask treats all points as clear.
extern "C" UNITY_AUDIODSP_EXPORT_API int Spatializer_ReadLevelProbePointsWithOcclusion(int token, std::uint32_t* revision,
    const float* positions, const std::uint8_t* blocked, float* powers, int count)
{
    return ReadLevelProbePoints(token, revision, positions, blocked, powers, count);
}

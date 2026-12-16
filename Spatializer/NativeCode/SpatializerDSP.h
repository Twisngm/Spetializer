#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

// Unity에 의존하지 않고 음원별로 상태를 소유하도록 하며, 처리 중에는 메모리를 할당하지 않기 위한 헤더.
namespace SpatializerDSP
{
    const int BandCount = 4;
    const double Pi = 3.14159265358979323846;

    inline bool IsFinite(float value)
    {
        // 플러그인의 빌드 옵션에서 수행할 검사
        std::uint32_t bits;
        std::memcpy(&bits, &value, sizeof(bits));
        return (bits & 0x7f800000u) != 0x7f800000u;
    }

    inline float Clamp(float value, float low, float high)
    {
        return value < low ? low : (value > high ? high : value);
    }

    inline int MillisecondsToSamples(float rate, float milliseconds)
    {
        return static_cast<int>(static_cast<double>(rate) * milliseconds / 1000.0 + 0.5);
    }

    class LinearRamp
    {
    public:
        explicit LinearRamp(float initial = 0) : current(initial), target(initial), step(0), remaining(0) {}
        void Snap(float value) { current = target = value; step = 0; remaining = 0; }
        void SetTarget(float value, int samples)
        {
            if (samples <= 0) { Snap(value); return; }
            if (value == target) return; // 프레임이나 블록마다 같은 값이 전달되어도 보간 재시도 금지
            target = value;
            remaining = samples;
            step = (target - current) / samples;
        }
        float Next()
        {
            if (remaining > 0)
            {
                current += step;
                if (--remaining == 0) current = target;
            }
            return current;
        }
        float Current() const { return current; }
        bool IsMoving() const { return remaining != 0; }
        int RemainingSamples() const { return remaining; }
    private:
        float current, target, step;
        int remaining;
    };

    class OcclusionFilter
    {
    public:
        void Reset()
        {
            amount.Snap(0.0f);
            ClearHistory();
        }

        void Configure(float rate, float target)
        {
            if (rate != sampleRate)
            {
                Reset();
                sampleRate = rate;
                const float cutoff = Clamp(1200.0f, 0.0f, rate * 0.45f);
                coefficient = static_cast<float>(1.0 - std::exp(-2.0 * Pi * cutoff / rate));
            }
            if (amount.Current() <= 0.0f && target > 0.0f)
                ClearHistory();
            amount.SetTarget(Clamp(target, 0.0f, 1.0f), MillisecondsToSamples(rate, 30.0f));
        }

        float NextAmount() { return amount.Next(); }
        bool IsBypassed() const { return amount.Current() <= 0.0f && !amount.IsMoving(); }

        float Process(float dry, float mix, int channel = 0)
        {
            if (mix <= 0.0f)
                return dry;

            constexpr float blockedGain = 0.25118864f; // -12 dB
            float low = dry;
            if (channel < MaxChannels)
            {
                float& previous = history[channel];
                low = previous + coefficient * (dry - previous);
                previous = std::fabs(low) < 1.0e-20f ? 0.0f : low;
            }
            return dry + mix * (blockedGain * low - dry);
        }

    private:
        void ClearHistory()
        {
            for (float& sample : history)
                sample = 0.0f;
        }

        static constexpr int MaxChannels = 8;
        float history[MaxChannels]{};
        float sampleRate = 0.0f;
        float coefficient = 0.0f;
        LinearRamp amount;
    };

    struct StereoFrame { float left, right; };

    struct Position { float x, y, z; };
    struct SpatialControls { float pan, blend, gain, distanceGain; };

    class MotionInterpolator
    {
    public:
        MotionInterpolator() : previous{ 0, 0, 0 }, position{ 0, 0, 0 }, sampleRate(0), initialized(false) {}
        void Reset() { initialized = false; }
        void Configure(const Position& targetPosition, const SpatialControls& target, float rate, float milliseconds)
        {
            const int samples = MillisecondsToSamples(rate, milliseconds);
            previous = initialized ? position : targetPosition;
            position = targetPosition;
            if (!initialized || sampleRate != rate)
            {
                pan.Snap(target.pan); blend.Snap(target.blend); gain.Snap(target.gain);
                distanceGain.Snap(target.distanceGain);
            }
            else
            {
                // 이전 보간이 진행 중이어도 새로운 값이 들어오면 마지막 출력값-새로운 목표로 보간 대상을 변경
                pan.SetTarget(target.pan, samples);
                blend.SetTarget(target.blend, samples);
                gain.SetTarget(target.gain, samples);
                distanceGain.SetTarget(target.distanceGain, samples);
            }
            initialized = true;
            sampleRate = rate;
        }
        SpatialControls Next() { return { pan.Next(), blend.Next(), gain.Next(), distanceGain.Next() }; }
        SpatialControls Current() const { return { pan.Current(), blend.Current(), gain.Current(), distanceGain.Current() }; }
        int RemainingSamples() const
        {
            return (std::max)({ pan.RemainingSamples(), blend.RemainingSamples(), gain.RemainingSamples(),
                distanceGain.RemainingSamples() });
        }
        Position PreviousPosition() const { return previous; }
    private:
        Position previous, position;
        LinearRamp pan, blend, gain, distanceGain;
        float sampleRate;
        bool initialized;
    };

    struct Coefficients { double b0, b1, b2, a1, a2; };

    class Biquad
    {
    public:
        Biquad() : z1(0), z2(0) {}
        void Reset() { z1 = z2 = 0; }
        double Process(double input, const Coefficients& c)
        {
            const double output = c.b0 * input + z1;
            z1 = c.b1 * input - c.a1 * output + z2;
            z2 = c.b2 * input - c.a2 * output;
            if (std::fabs(z1) < 1.0e-30) z1 = 0;
            if (std::fabs(z2) < 1.0e-30) z2 = 0;
            return output;
        }
    private:
        double z1, z2;
    };

    struct Atmosphere
    {
        float pressureKPa;
        float temperatureCelsius;
        float relativeHumidityPercent;

        bool operator==(const Atmosphere& other) const
        {
            return pressureKPa == other.pressureKPa && temperatureCelsius == other.temperatureCelsius &&
                relativeHumidityPercent == other.relativeHumidityPercent;
        }
    };

    // ISO 9613-1 pure-tone air absorption.
    class AirAbsorptionModel
    {
    public:
        explicit AirAbsorptionModel(const Atmosphere& air)
        {
            const double pressureRatio = air.pressureKPa / 101.325;
            const double temperature = air.temperatureCelsius + 273.15;
            const double temperatureRatio = temperature / 293.15;
            const double saturationRatio = std::pow(10.0, 4.6151 - 6.8346 * std::pow(273.16 / temperature, 1.261));
            const double waterPercent = air.relativeHumidityPercent * saturationRatio / pressureRatio;
            oxygenFrequency = pressureRatio * (24.0 + 40400.0 * waterPercent * (0.02 + waterPercent) / (0.391 + waterPercent));
            nitrogenFrequency = pressureRatio / std::sqrt(temperatureRatio) *
                (9.0 + 280.0 * waterPercent * std::exp(-4.17 * (std::pow(temperatureRatio, -1.0 / 3.0) - 1.0)));
            classical = 1.84e-11 * std::sqrt(temperatureRatio) / pressureRatio;
            const double relaxationScale = std::pow(temperatureRatio, -2.5);
            oxygen = relaxationScale * 0.01275 * std::exp(-2239.1 / temperature);
            nitrogen = relaxationScale * 0.1068 * std::exp(-3352.0 / temperature);
        }

        double LossDbPerMeter(double frequencyHz) const
        {
            const double f2 = frequencyHz * frequencyHz;
            return 8.686 * f2 * (classical + oxygen / (oxygenFrequency + f2 / oxygenFrequency)
                + nitrogen / (nitrogenFrequency + f2 / nitrogenFrequency));
        }

    private:
        double oxygenFrequency, nitrogenFrequency, classical, oxygen, nitrogen;
    };

    struct AirAbsorptionResponse
    {
        static constexpr int ShelfCount = 7;
        struct Shelf { double cosine, sine, lossDbPerMeter; };

        void Configure(float rate, const Atmosphere& air)
        {
            if (rate == sampleRate && air == atmosphere)
                return;
            sampleRate = rate;
            atmosphere = air;
            count = 0;

            const double anchors[ShelfCount] = { 500, 1000, 2000, 4000, 8000, 12000, 20000 };
            const AirAbsorptionModel model(air);
            const double upperFrequency = rate * 0.45;
            double previous = 250.0;
            for (double anchor : anchors)
            {
                const double frequency = anchor < upperFrequency ? anchor : upperFrequency;
                // Overlapping shelves fit the rising magnitude curve more closely
                // with centers biased toward the upper anchor.
                const double center = previous * std::pow(frequency / previous, 0.72);
                const double omega = 2.0 * Pi * center / rate;
                shelves[count++] = { std::cos(omega), std::sin(omega), model.LossDbPerMeter(frequency) };
                if (frequency == upperFrequency)
                    break;
                previous = frequency;
            }
        }

        Shelf shelves[ShelfCount];
        float sampleRate = 0.0f;
        Atmosphere atmosphere{};
        int count = 0;
    };

    // The shelf gains approximate the continuous ISO magnitude curve. Identity is exact
    // with zero path length. Filter history belongs to a single receiver.
    class AirAbsorptionFilter
    {
    public:
        void Reset() { *this = AirAbsorptionFilter{}; }

        void Configure(double pathMeters, const AirAbsorptionResponse& response, float milliseconds)
        {
            const float rate = response.sampleRate;
            if (initialized && pathMeters == path && rate == sampleRate && response.atmosphere == atmosphere &&
                milliseconds == smoothingMs)
                return;

            const bool snap = !initialized || rate != sampleRate;
            const bool alreadyBypassed = path == 0.0 && !progress.IsMoving();
            initialized = true;
            path = pathMeters;
            sampleRate = rate;
            atmosphere = response.atmosphere;
            smoothingMs = milliseconds;
            sectionCount = response.count;
            if (alreadyBypassed && path == 0.0)
                return;

            double previousLoss = 0.0;
            for (int i = 0; i < AirAbsorptionResponse::ShelfCount; ++i)
            {
                Section& section = sections[i];
                section.start = section.current;
                section.target = Identity();
                if (path > 0.0 && i < sectionCount)
                {
                    const auto& shelf = response.shelves[i];
                    const double loss = shelf.lossDbPerMeter * path;
                    const double cappedLoss = loss < 100.0 ? loss : 100.0;
                    if (cappedLoss > previousLoss)
                        section.target = HighShelf(shelf, cappedLoss - previousLoss);
                    previousLoss = cappedLoss;
                }
                const auto& a = section.start;
                const auto& b = section.target;
                section.delta = { b.b0 - a.b0, b.b1 - a.b1, b.b2 - a.b2, b.a1 - a.a1, b.a2 - a.a2 };
                if (snap)
                    section.filter.Reset();
            }
            const int samples = snap ? 0 : MillisecondsToSamples(rate, milliseconds);
            progress.Snap(samples > 0 ? 0.0f : 1.0f);
            progress.SetTarget(1.0f, samples);
            if (samples == 0)
                SetCoefficients(1.0f);
        }

        float Process(float input)
        {
            if (progress.IsMoving())
                SetCoefficients(progress.Next());
            if (IsBypassed())
                return input;

            double output = input;
            for (int i = 0; i < sectionCount; ++i)
            {
                Section& section = sections[i];
                output = section.filter.Process(output, section.current);
            }
            return static_cast<float>(output);
        }

        bool IsBypassed() const { return path == 0.0 && !progress.IsMoving(); }

    private:
        static Coefficients Identity() { return { 1.0, 0.0, 0.0, 0.0, 0.0 }; }

        // Second-order high shelf, with unity DC gain and shelf slope S = 1.
        static Coefficients HighShelf(const AirAbsorptionResponse::Shelf& shelf, double lossDb)
        {
            const double a = std::pow(10.0, -lossDb / 40.0);
            const double cosine = shelf.cosine;
            const double plus = a + 1.0, minus = a - 1.0;
            const double slope = std::sqrt(2.0 * a) * shelf.sine;
            const double scale = 1.0 / (plus - minus * cosine + slope);
            return { a * (plus + minus * cosine + slope) * scale,
                -2.0 * a * (minus + plus * cosine) * scale,
                a * (plus + minus * cosine - slope) * scale,
                2.0 * (minus - plus * cosine) * scale,
                (plus - minus * cosine - slope) * scale };
        }

        void SetCoefficients(double amount)
        {
            for (Section& section : sections)
            {
                const auto& a = section.start;
                const auto& d = section.delta;
                section.current = { a.b0 + amount * d.b0, a.b1 + amount * d.b1,
                    a.b2 + amount * d.b2, a.a1 + amount * d.a1, a.a2 + amount * d.a2 };
                if (amount == 1.0 && section.target.b0 == 1.0)
                    section.filter.Reset();
            }
        }

        struct Section
        {
            Biquad filter;
            Coefficients start = Identity(), target = Identity(), current = Identity();
            Coefficients delta{};
        };
        Section sections[AirAbsorptionResponse::ShelfCount];
        LinearRamp progress{ 1.0f };
        double path = 0.0;
        float sampleRate = 0.0f, smoothingMs = 0.0f;
        Atmosphere atmosphere{};
        int sectionCount = 0;
        bool initialized = false;
    };

    struct CrossoverDesign
    {
        Coefficients low, high, allpass;
        void Configure(float frequency, float sampleRate)
        {
            const double omega = 2 * Pi * frequency / sampleRate;
            const double cosine = std::cos(omega);
            const double alpha = std::sin(omega) / std::sqrt(2.0); // 진폭 완화 필터의 Q값은 1/sqrt(2)
            const double norm = 1 / (1 + alpha);
            const double a1 = -2 * cosine * norm;
            const double a2 = (1 - alpha) * norm;
            low = { (1 - cosine) * 0.5 * norm, (1 - cosine) * norm, (1 - cosine) * 0.5 * norm, a1, a2 };
            high = { (1 + cosine) * 0.5 * norm, -(1 + cosine) * norm, (1 + cosine) * 0.5 * norm, a1, a2 };
            // LR4 저역·고역 출력을 합친 전달함수가 해당 필터와 동일함.
            allpass = { a2, a1, 1, a1, a2 };
        }
    };

    class LR4Split
    {
    public:
        void Reset() { for (int i = 0; i < 2; ++i) { low[i].Reset(); high[i].Reset(); } }
        void Process(double input, const CrossoverDesign& c, double& lowOut, double& highOut)
        {
            lowOut = low[1].Process(low[0].Process(input, c.low), c.low);
            highOut = high[1].Process(high[0].Process(input, c.high), c.high);
        }
    private:
        Biquad low[2], high[2];
    };

    inline void SanitizeCrossovers(float sampleRate, const float* requested, float* result)
    {
        const float maximum = Clamp(sampleRate * 0.45f, 80, 20000);
        // Low/Mid/High의 순서를 유지하고 경계 주파수 사이 간격은 최소 1Hz로 제한
        result[0] = Clamp(IsFinite(requested[0]) ? requested[0] : 250, 20, maximum - 2);
        result[1] = Clamp(IsFinite(requested[1]) ? requested[1] : 2000, result[0] + 1, maximum - 1);
        result[2] = Clamp(IsFinite(requested[2]) ? requested[2] : 6000, result[1] + 1, maximum);
    }

    class FourBandSplitter
    {
    public:
        FourBandSplitter() : sampleRate(0), crossovers{ 0, 0, 0 } {}
        bool Configure(float rate, const float* frequencies)
        {
            rate = IsFinite(rate) && rate >= 1000 ? rate : 48000;
            float sanitized[3];
            SanitizeCrossovers(rate, frequencies, sanitized);
            bool changed = rate != sampleRate;
            for (int i = 0; i < 3; ++i) changed = changed || sanitized[i] != crossovers[i];
            if (!changed) return false;
            const bool newRate = rate != sampleRate;
            sampleRate = rate;
            for (int i = 0; i < 3; ++i)
            {
                crossovers[i] = sanitized[i];
                designs[i].Configure(crossovers[i], sampleRate);
            }
            if (newRate) Reset();
            return true;
        }
        void Reset()
        {
            for (int c = 0; c < 2; ++c)
            {
                channels[c].middle.Reset(); channels[c].lower.Reset(); channels[c].upper.Reset();
                channels[c].lowCompensation.Reset(); channels[c].highCompensation.Reset();
            }
        }
        void Process(const StereoFrame& input, StereoFrame* bands)
        {
            for (int c = 0; c < 2; ++c)
            {
                Channel& channel = channels[c];
                double lower, upper, b0, b1, b2, b3;
                channel.middle.Process(c == 0 ? input.left : input.right, designs[1], lower, upper);
                // 반대쪽 분기의 올패스를 적용해 4개 대역 출력의 위상을 조정
                lower = channel.lowCompensation.Process(lower, designs[2].allpass);
                upper = channel.highCompensation.Process(upper, designs[0].allpass);
                channel.lower.Process(lower, designs[0], b0, b1);
                channel.upper.Process(upper, designs[2], b2, b3);
                const double values[4] = { b0, b1, b2, b3 };
                for (int b = 0; b < BandCount; ++b)
                    (c == 0 ? bands[b].left : bands[b].right) = static_cast<float>(values[b]);
            }
        }
        const float* Frequencies() const { return crossovers; }
    private:
        struct Channel
        {
            LR4Split middle, lower, upper;
            Biquad lowCompensation, highCompensation;
        } channels[2];
        CrossoverDesign designs[3];
        float sampleRate, crossovers[3];
    };

    struct BandContext { int band; float sampleRate; };
    typedef void (*BandProcessCallback)(void* state, StereoFrame& frame, const BandContext& context);
    typedef void (*BandResetCallback)(void* state);

    // 슬롯은 해당 음원이 소유한 상태를 참조하며, 생성 시에만 등록하고 처리 중에는 변경 x
    // 콜백에서 메모리 할당이나 대기x 신호 지연을 추가x
    class BandEffectChain
    {
    public:
        static const int Capacity = 2;
        BandEffectChain() : count(0) {}
        bool Add(void* state, BandProcessCallback process, BandResetCallback reset = nullptr)
        {
            if (process == nullptr || count == Capacity) return false;
            slots[count++] = { state, process, reset };
            return true;
        }
        void Reset()
        {
            for (int i = 0; i < count; ++i) if (slots[i].reset) slots[i].reset(slots[i].state);
        }
        void Process(StereoFrame& frame, const BandContext& context)
        {
            for (int i = 0; i < count; ++i) slots[i].process(slots[i].state, frame, context);
        }
    private:
        struct Slot { void* state; BandProcessCallback process; BandResetCallback reset; };
        Slot slots[Capacity];
        int count;
    };

    struct BandSettings { float gain, drive, wet; };

    class BandProcessor
    {
    public:
        BandProcessor() : gain(1), drive(1), wet(0) {}
        BandProcessor(const BandProcessor&) = delete;
        BandProcessor& operator=(const BandProcessor&) = delete;
        void Configure(const BandSettings& settings, int rampSamples, bool snap)
        {
            const float g = Clamp(IsFinite(settings.gain) ? settings.gain : 1, 0, 4);
            const float d = Clamp(IsFinite(settings.drive) ? settings.drive : 1, 1, 8);
            const float w = Clamp(IsFinite(settings.wet) ? settings.wet : 0, 0, 1);
            if (snap) { gain.Snap(g); drive.Snap(d); wet.Snap(w); }
            else { gain.SetTarget(g, rampSamples); drive.SetTarget(d, rampSamples); wet.SetTarget(w, rampSamples); }
        }
        void Process(StereoFrame& frame, const BandContext& context)
        {
            const float value = gain.Next();
            frame.left *= value;
            frame.right *= value;
            ApplySaturation(frame);
            chain.Process(frame, context);
        }

        BandEffectChain chain;
    private:
        void ApplySaturation(StereoFrame& frame)
        {
            const float d = drive.Next();
            const float w = wet.Next();
            if (w == 0) return;
            if (d != normalizedDrive)
            {
                normalization = 1 / std::tanh(d);
                normalizedDrive = d;
            }
            frame.left += w * (std::tanh(frame.left * d) * normalization - frame.left);
            frame.right += w * (std::tanh(frame.right * d) * normalization - frame.right);
        }
        LinearRamp gain, drive, wet;
        float normalizedDrive = 0.0f;
        float normalization = 0.0f;
    };

    class FourBandProcessor
    {
    public:
        FourBandProcessor() : sampleRate(0), initialized(false), processing(false) {}
        void Configure(float rate, const float* frequencies, bool enabled, const BandSettings* settings)
        {
            rate = IsFinite(rate) && rate >= 1000 ? rate : 48000;
            const bool snap = !initialized || sampleRate != rate;
            sampleRate = rate;
            splitter.Configure(rate, frequencies);
            const int rampSamples = MillisecondsToSamples(rate, 5); // 효과 파라미터를 5ms 동안 보간
            for (int b = 0; b < BandCount; ++b)
            {
                if (snap) bands[b].chain.Reset();
                bands[b].Configure(settings[b], rampSamples, snap);
            }
            if (snap) mix.Snap(enabled ? 1.0f : 0.0f);
            else mix.SetTarget(enabled ? 1.0f : 0.0f, rampSamples);
            initialized = true;
        }
        StereoFrame Process(const StereoFrame& input)
        {
            if (BypassBlock()) return input;
            if (!processing) { splitter.Reset(); for (int b = 0; b < BandCount; ++b) bands[b].chain.Reset(); processing = true; }
            StereoFrame split[BandCount];
            splitter.Process(input, split);
            StereoFrame output = { 0, 0 };
            for (int b = 0; b < BandCount; ++b)
            {
                const BandContext context = { b, sampleRate };
                bands[b].Process(split[b], context);
                output.left += split[b].left; output.right += split[b].right;
            }
            const float amount = mix.Next();
            if (amount == 1) return output;
            return { input.left + amount * (output.left - input.left), input.right + amount * (output.right - input.right) };
        }
        bool BypassBlock()
        {
            if (mix.Current() != 0.0f || mix.IsMoving()) return false;
            processing = false;
            return true;
        }
        void Reset()
        {
            splitter.Reset();
            for (int b = 0; b < BandCount; ++b) bands[b].chain.Reset();
            initialized = processing = false;
        }
        BandProcessor bands[BandCount];
    private:
        FourBandSplitter splitter;
        LinearRamp mix;
        float sampleRate;
        bool initialized, processing;
    };
}

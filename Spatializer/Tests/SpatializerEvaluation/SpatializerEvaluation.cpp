// Executes the deployed DLL, not a copy of its DSP equations. Windows x64 only.
// Constant (1,1) input is a coefficient probe, not a listening stimulus.
#include <windows.h>
#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <limits>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>
#pragma warning(push)
#pragma warning(disable: 4201) // The unmodified Unity SDK ABI uses an anonymous struct/union.
#include "../../NativeCode/AudioPluginInterface.h"
#pragma warning(pop)
#include "../../NativeCode/SpatializerParameters.h"

namespace fs = std::filesystem;
constexpr double Pi = 3.14159265358979323846;
using Pair = std::array<double, 2>;
using Snapshot = int (__cdecl*)(float*, int);
using CreateLevelProbe = int (__cdecl*)();
using DestroyLevelProbe = void (__cdecl*)(int);
using ReadLevelGrid = int (__cdecl*)(int, std::uint32_t*, int, float, float*, float*, int);
using ReadLevelPoints = int (__cdecl*)(int, std::uint32_t*, const float*, float*, int);
using ReadOccludedLevelPoints = int (__cdecl*)(int, std::uint32_t*, const float*, const std::uint8_t*, float*, int);
UnityAudioEffectDefinition* definition = nullptr;
Snapshot snapshot = nullptr;
fs::path outputDirectory;
std::ofstream checks;
int failures = 0, checkCount = 0;
volatile double benchmarkSink = 0;

std::ofstream Csv(const char* name, const char* header)
{
    std::ofstream file(outputDirectory / name);
    if (!file) throw std::runtime_error(std::string("Cannot write ") + name);
    file << std::setprecision(12) << header << '\n';
    return file;
}
void Check(const std::string& name, double actual, double limit, const char* detail)
{
    const bool pass = std::isfinite(actual) && actual <= limit;
    checks << name << ',' << (pass ? "PASS" : "FAIL") << ',' << actual << ',' << limit << ',' << detail << '\n';
    ++checkCount;
    if (!pass) { ++failures; std::cerr << "FAIL " << name << ": " << actual << " > " << limit << '\n'; }
}
void Require(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}
void Identity(float* matrix)
{
    std::fill(matrix, matrix + 16, 0.0f);
    matrix[0] = matrix[5] = matrix[10] = matrix[15] = 1.0f;
}
Pair OracleGains(double x, double z)
{
    const double horizontal = std::hypot(x, z);
    const double pan = horizontal <= 1e-6 ? 0 : std::clamp(x / horizontal, -1.0, 1.0);
    const double angle = (pan + 1) * Pi / 4;
    return { std::cos(angle), std::sin(angle) };
}
class Source
{
public:
    UnityAudioEffectState state{};
    UnityAudioSpatializerData spatial{};
    explicit Source(int sampleRate = 48000, unsigned int hostApi = UNITY_AUDIO_PLUGIN_API_VERSION)
    {
        Identity(spatial.listenermatrix); Identity(spatial.sourcematrix);
        spatial.spatialblend = 1; spatial.minDistance = 1; spatial.maxDistance = 500;
        state.structsize = sizeof(state); state.samplerate = sampleRate;
        state.hostapiversion = hostApi;
        state.flags = UnityAudioEffectStateFlags_IsPlaying;
        state.internal = this; // Non-null synthetic host token; plugin must never dereference it.
        state.spatializerdata = &spatial; state.dspbuffersize = 1024;
        Require(definition->create(&state) == UNITY_AUDIODSP_OK, "create failed");
        Require(state.effectdata != nullptr, "missing effect state");
        Set(Spatializer::P_GAIN, 1);
    }
    ~Source() { if (state.effectdata) definition->release(&state); }
    Source(const Source&) = delete;
    Source& operator=(const Source&) = delete;
    void Set(int parameter, float value)
    {
        Require(definition->setfloatparameter(&state, parameter, value) == UNITY_AUDIODSP_OK, "set parameter failed");
    }
    float Get(int parameter)
    {
        float value = 0;
        Require(definition->getfloatparameter(&state, parameter, &value, nullptr) == UNITY_AUDIODSP_OK, "get parameter failed");
        return value;
    }
    float ReportDistance(float distance, float incoming)
    {
        Require(spatial.distanceattenuationcallback != nullptr, "distance callback missing");
        float gain = 0;
        Require(spatial.distanceattenuationcallback(&state, distance, incoming, &gain) == UNITY_AUDIODSP_OK,
                "distance callback failed");
        return gain;
    }
    void Position(double x, double y, double z)
    {
        spatial.sourcematrix[12] = static_cast<float>(x);
        spatial.sourcematrix[13] = static_cast<float>(y);
        spatial.sourcematrix[14] = static_cast<float>(z);
    }
    void Pan(double pan) { Position(pan, 0, std::sqrt(std::max(0.0, 1 - pan * pan))); }
    void Process(float* input, float* output, int frames, int inChannels = 2, int outChannels = 2)
    {
        state.dspbuffersize = frames;
        Require(definition->process(&state, input, output, frames, inChannels, outChannels) == UNITY_AUDIODSP_OK, "process failed");
        state.prevdsptick = state.currdsptick;
        state.currdsptick += frames;
    }
    Pair Probe()
    {
        float input[2] = { 1, 1 }, output[2] = {};
        Process(input, output, 1);
        return { output[0], output[1] };
    }
    void Reset() { Require(definition->reset(&state) == UNITY_AUDIODSP_OK, "reset failed"); }
};

void ParameterChecks()
{
    auto file = Csv("parameters.csv", "index,name,minimum,maximum,default_value");
    Check("parameter_count", std::abs(static_cast<int>(definition->numparameters) - Spatializer::P_NUM), 0, "ABI regression");
    Require(definition->numparameters == Spatializer::P_NUM, "DLL parameter ABI differs from source; rebuild the subject DLL");
    Source source;
    for (int i = 0; i < Spatializer::P_NUM; ++i)
    {
        const auto& actual = definition->paramdefs[i];
        const auto& expected = Spatializer::Parameters[i];
        file << i << ',' << actual.name << ',' << actual.min << ',' << actual.max << ',' << actual.defaultval << '\n';
        const double error = std::max({ std::abs(actual.min - expected.minimum), std::abs(actual.max - expected.maximum), std::abs(actual.defaultval - expected.initial) });
        Check("parameter_definition_" + std::to_string(i), error, 0, "DLL metadata vs source contract");
    }
    const float original = source.Get(Spatializer::P_GAIN);
    for (float bad : { std::numeric_limits<float>::quiet_NaN(), std::numeric_limits<float>::infinity(), -std::numeric_limits<float>::infinity() })
    {
        const int result = definition->setfloatparameter(&source.state, Spatializer::P_GAIN, bad);
        Check("reject_nonfinite_parameter", result == UNITY_AUDIODSP_ERR_UNSUPPORTED && source.Get(Spatializer::P_GAIN) == original ? 0 : 1, 0, "rejected setter must preserve previous value");
    }
    Check("reject_negative_parameter_index", definition->setfloatparameter(&source.state, -1, 1) == UNITY_AUDIODSP_ERR_UNSUPPORTED ? 0 : 1, 0, "invalid ABI index");
    Check("reject_past_end_parameter_index", definition->setfloatparameter(&source.state, Spatializer::P_NUM, 1) == UNITY_AUDIODSP_ERR_UNSUPPORTED ? 0 : 1, 0, "invalid ABI index");
    source.Set(Spatializer::P_GAIN, -1); Check("gain_lower_clamp", source.Get(Spatializer::P_GAIN), 0, "clamp to zero");
    source.Set(Spatializer::P_GAIN, 99); Check("gain_upper_clamp", std::abs(source.Get(Spatializer::P_GAIN) - 4), 0, "clamp to four");
}

void GeometryChecks()
{
    auto file = Csv("geometry.csv", "case_id,listener_yaw_deg,expected_x,expected_y,expected_z,actual_x,actual_y,actual_z,position_max_error,azimuth_error_deg,elevation_error_deg");
    const std::array<std::array<double, 3>, 7> locations = {{ {-2,0,0},{0,0,2},{0,0,-2},{1,2,3},{0,3,0},{0,0,0},{-4,-2,-3} }};
    double maxPosition = 0, maxAzimuth = 0, maxElevation = 0;
    int id = 0;
    for (double yaw : {0.,45.,90.,180.,270.}) for (int translated : {0,1}) for (const auto& local : locations)
    {
        Source source; source.Set(Spatializer::P_MOTION_SMOOTHING_MS, 0);
        const double a = yaw * Pi / 180, c = std::cos(a), s = std::sin(a);
        const double tx = translated ? -3 : 0, ty = translated ? 1.5 : 0, tz = translated ? 4 : 0;
        auto* m = source.spatial.listenermatrix;
        m[0] = static_cast<float>(c); m[8] = static_cast<float>(-s);
        m[2] = static_cast<float>(s); m[10] = static_cast<float>(c);
        m[12] = static_cast<float>(-c*tx+s*tz); m[13] = static_cast<float>(-ty); m[14] = static_cast<float>(-s*tx-c*tz);
        source.Position(tx+c*local[0]+s*local[2], ty+local[1], tz-s*local[0]+c*local[2]);
        source.Probe();
        float values[5]{};
        Require(snapshot(values, 5) == 1, "snapshot read failed");
        double positionError = 0;
        for (int k=0; k<3; ++k) positionError = std::max(positionError, std::abs(values[k]-local[k]));
        const double horizontal = std::hypot(local[0],local[2]);
        double azimuth = horizontal <= 1e-6 ? 0 : std::atan2(local[0],local[2])*180/Pi;
        if (azimuth < 0) azimuth += 360;
        double azimuthError = std::abs(values[3]-azimuth); azimuthError = std::min(azimuthError, 360-azimuthError);
        const double elevation = std::atan2(local[1],horizontal)*180/Pi;
        // At coincident positions the angle is undefined; don't grade amplified float cancellation.
        const bool defined = std::hypot(horizontal, local[1]) > 1e-5;
        const double elevationError = defined ? std::abs(values[4]-elevation) : 0;
        if (defined) { maxAzimuth=std::max(maxAzimuth,azimuthError); maxElevation=std::max(maxElevation,elevationError); }
        maxPosition=std::max(maxPosition,positionError);
        file << id++ << ',' << yaw << ',' << local[0] << ',' << local[1] << ',' << local[2] << ',' << values[0] << ',' << values[1] << ',' << values[2] << ',' << positionError << ',' << azimuthError << ',' << elevationError << '\n';
    }
    Check("geometry_position_max",maxPosition,1e-5,"synthetic translated and rotated listener matrices; Unity-unit error");
    Check("geometry_azimuth_max_deg",maxAzimuth,1e-3,"circular angle difference; coincident positions excluded");
    Check("geometry_elevation_max_deg",maxElevation,1e-3,"coincident positions excluded");
}

void StaticPanningChecks()
{
    auto file=Csv("panning.csv","azimuth_deg,elevation_deg,blend,actual_left,actual_right,expected_left,expected_right,max_coefficient_error,power_error");
    double maxError=0,maxPower=0;
    for (int azimuth=-180;azimuth<=180;azimuth+=5) for(int elevation : {-60,0,60}) for(float blend : {0.f,0.5f,1.f})
    {
        Source source; source.Set(Spatializer::P_MOTION_SMOOTHING_MS,0); source.spatial.spatialblend=blend;
        const double a=azimuth*Pi/180, e=elevation*Pi/180;
        source.Position(4*std::cos(e)*std::sin(a),4*std::sin(e),4*std::cos(e)*std::cos(a));
        const auto actual=source.Probe();
        const auto g=OracleGains(source.spatial.sourcematrix[12],source.spatial.sourcematrix[14]);
        const Pair expected={1-blend+blend*g[0],1-blend+blend*g[1]};
        const double error=std::max(std::abs(actual[0]-expected[0]),std::abs(actual[1]-expected[1]));
        const double power=std::abs(actual[0]*actual[0]+actual[1]*actual[1]-1);
        maxError=std::max(maxError,error); if(blend==1) maxPower=std::max(maxPower,power);
        file<<azimuth<<','<<elevation<<','<<blend<<','<<actual[0]<<','<<actual[1]<<','<<expected[0]<<','<<expected[1]<<','<<error<<','<<power<<'\n';
    }
    Check("panning_max_coefficient_error",maxError,2e-6,"double-precision analytic oracle; includes spatial blend");
    Check("static_equal_power_max_error",maxPower,2e-6,"only blend=1 and output gain=1; mono coefficient probe");
}

void MotionMeasurements()
{
    auto summary=Csv("motion_summary.csv","trajectory,sample_rate,smoothing_ms,frames,control_period_samples,trace_stride,max_coefficient_delta,tracking_rmse,max_power_error,step_reached_after_samples,expected_step_samples,nonfinite_outputs");
    auto trace=Csv("motion_trace.csv","trajectory,sample_rate,smoothing_ms,sample_index,time_ms,target_left,target_right,actual_left,actual_right");
    for(int rate : {44100,48000,96000}) for(float milliseconds : {0.f,5.f,10.f,20.f}) for(int circular : {0,1})
    {
        Source source(rate); source.Set(Spatializer::P_MOTION_SMOOTHING_MS,milliseconds); source.Pan(-1);
        Pair previous=source.Probe();
        const int frames=circular?rate*2:rate/10;
        const int period=static_cast<int>(std::lround(rate*0.01));
        const int stride=circular?48:1;
        const int expectedSamples=milliseconds==0?1:static_cast<int>(std::lround(rate*milliseconds/1000));
        std::vector<float> input(2*period,1),output(2*period);
        double maxDelta=0,sumSquared=0,maxPower=0; int reached=-1,nonfinite=0;
        Pair target{};
        for(int start=0;start<frames;start+=period)
        {
            const double angle=-Pi/2+2*Pi*start/rate;
            if(circular) source.Position(std::sin(angle),0,std::cos(angle)); else source.Pan(1);
            target=OracleGains(source.spatial.sourcematrix[12],source.spatial.sourcematrix[14]);
            const int count=std::min(period,frames-start);
            source.Process(input.data(),output.data(),count);
            for(int n=0;n<count;++n)
            {
                const int index=start+n; Pair actual={output[2*n],output[2*n+1]};
                for(int c=0;c<2;++c)
                {
                    if(!std::isfinite(actual[c])) ++nonfinite;
                    maxDelta=std::max(maxDelta,std::abs(actual[c]-previous[c]));
                    sumSquared+=(actual[c]-target[c])*(actual[c]-target[c]);
                }
                maxPower=std::max(maxPower,std::abs(actual[0]*actual[0]+actual[1]*actual[1]-1));
                if(!circular && reached<0 && std::abs(actual[0])<1e-7 && std::abs(actual[1]-1)<1e-7) reached=index+1;
                if(rate==48000 && (index%stride==0 || (!circular && index+1==expectedSamples)))
                    trace<<(circular?"circle_1rev_per_sec":"step_left_to_right")<<','<<rate<<','<<milliseconds<<','<<index<<','<<(index+1)*1000.0/rate<<','<<target[0]<<','<<target[1]<<','<<actual[0]<<','<<actual[1]<<'\n';
                previous=actual;
            }
        }
        summary<<(circular?"circle_1rev_per_sec":"step_left_to_right")<<','<<rate<<','<<milliseconds<<','<<frames<<','<<period<<','<<stride<<','<<maxDelta<<','<<std::sqrt(sumSquared/(2*frames))<<','<<maxPower<<','<<reached<<','<<(circular?-1:expectedSamples)<<','<<nonfinite<<'\n';
        const std::string id=std::to_string(rate)+"_"+std::to_string(static_cast<int>(milliseconds))+"_"+(circular?"circle":"step");
        Check("motion_power_"+id,maxPower,2e-6,"unit mono probe; this is not total mixed audio power");
        Check("motion_finite_"+id,nonfinite,0,"two output channels");
        if(!circular) Check("motion_reach_"+id,std::abs(reached-expectedSamples),0,"samples from first accepted target; not device latency");
    }
}

struct Event { int sample; double pan; float gain; };
const std::array<Event,7> Events={{{0,-1,1},{311,1,0.8f},{919,-0.25,1.2f},{1801,0.75,0.6f},{2713,-0.9,1},{5003,0.1,1},{7901,1,1}}};
std::vector<float> PartitionRender(int blockSize,float milliseconds,bool multiband)
{
    Source source; source.Set(Spatializer::P_MOTION_SMOOTHING_MS,milliseconds); source.Set(Spatializer::P_MULTIBAND,multiband?1.f:0.f);
    constexpr int frames=12000;
    std::vector<float> input(frames*2),output(frames*2);
    std::uint32_t seed=0x12345678;
    for(float& value:input) { seed^=seed<<13; seed^=seed>>17; seed^=seed<<5; value=static_cast<float>((static_cast<double>(seed)/4294967295.0-0.5)*0.25); }
    int event=0;
    for(int n=0;n<frames;)
    {
        if(event<static_cast<int>(Events.size()) && Events[event].sample==n)
        { source.Pan(Events[event].pan);source.Set(Spatializer::P_GAIN,Events[event].gain);++event; }
        const int end=event<static_cast<int>(Events.size())?Events[event].sample:frames;
        const int count=std::min({blockSize,frames-n,end-n});
        source.Process(input.data()+2*n,output.data()+2*n,count);n+=count;
    }
    return output;
}
void PartitionChecks()
{
    auto schedule=Csv("partition_events.csv","sample_index,pan,output_gain");
    for(const auto& event:Events) schedule<<event.sample<<','<<event.pan<<','<<event.gain<<'\n';
    auto file=Csv("partition.csv","sample_rate,smoothing_ms,multiband,reference_block_frames,test_block_frames,frames,max_abs_output_error,output_rmse");
    for(float ms:{0.f,5.f,20.f}) for(bool bands:{false,true})
    {
        const auto reference=PartitionRender(1,ms,bands);
        for(int block:{37,256,512,1024})
        {
            const auto actual=PartitionRender(block,ms,bands);double maximum=0,squared=0;
            for(size_t i=0;i<reference.size();++i) { const double d=actual[i]-reference[i];maximum=std::max(maximum,std::abs(d));squared+=d*d; }
            file<<48000<<','<<ms<<','<<bands<<",1,"<<block<<",12000,"<<maximum<<','<<std::sqrt(squared/reference.size())<<'\n';
            Check("partition_"+std::to_string(static_cast<int>(ms))+"_"+std::to_string(bands)+"_"+std::to_string(block),maximum,2e-6,"same sample-timestamped events; blocks split at event boundaries");
        }
    }
}

void AttenuationChecks()
{
    auto file=Csv("attenuation_callback.csv","mode,distance,attenuation_in,expected_callback_gain,actual_callback_gain,absolute_error,scope");
    double maximum=0;
    for(int mode:{0,1}) for(double distance:{0.,0.5,1.,2.,4.,8.,16.,64.,500.})
    {
        Source source;
        if(mode==1) { source.Set(Spatializer::P_AUDIOSRCATTN,0);source.Set(Spatializer::P_CUSTOMFALLOFF,1); }
        constexpr float incoming=0.37f;
        const float actual=source.ReportDistance(static_cast<float>(distance),incoming);
        const double expected=mode==0?incoming:1/std::max(1.0,distance);
        const double error=std::abs(actual-expected);
        maximum=std::isfinite(error)?std::max(maximum,error):std::numeric_limits<double>::infinity();
        file<<(mode==0?"default_host_passthrough":"existing_custom_inverse_enabled")<<','<<distance<<','<<incoming<<','<<expected<<','<<actual<<','<<error<<",callback_only_not_unity_rendered_audio\n";
    }
    Check("attenuation_callback_error",maximum,1e-7,"tests existing callback only; no custom Linear model or Unity gain application claimed");
}

void DistanceOutputChecks()
{
    Check("distance_delegation_flag",
          (definition->flags & UnityAudioEffectDefinitionFlags_AppliesDistanceAttenuation) ? 0 : 1, 0,
          "modern host delegates gain to the spatializer");

    constexpr int frames = 256;
    std::array<float, 2 * frames> input{}, reference{}, attenuated{};
    for (int n = 0; n < frames; ++n)
    {
        input[2 * n] = static_cast<float>(0.7 * std::sin(n * 0.08) + 0.2 * std::sin(n * 1.3));
        input[2 * n + 1] = static_cast<float>(0.4 * std::sin(n * 0.32) + 0.2 * std::sin(n * 2.1));
    }

    for (int bands : {0, 1}) for (float blend : {0.f, 0.5f, 1.f})
    for (float distance : {0.f, 0.5f, 1.f, 2.f, 4.f, 8.f, 512.f})
    {
        Source unattenuated, inverse;
        for (Source* source : {&unattenuated, &inverse})
        {
            source->Set(Spatializer::P_MOTION_SMOOTHING_MS, 0);
            source->Set(Spatializer::P_GAIN, 1.75f);
            source->Set(Spatializer::P_MULTIBAND, static_cast<float>(bands));
            source->spatial.spatialblend = blend;
            source->Position(0.36 * distance, 0.8 * distance, 0.48 * distance);
            for (int band = 0; band < 4; ++band)
            {
                source->Set(Spatializer::P_BAND_DRIVE_LOW + band, 8);
                source->Set(Spatializer::P_BAND_WET_LOW + band, 1);
            }
        }
        inverse.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
        // A deliberately different host value reveals any reliance on the audibility callback in DSP.
        const double inverseGain = 1 / std::max(1.0, static_cast<double>(distance));
        const std::string scenario = "_bands" + std::to_string(bands) + "_blend" +
            std::to_string(blend) + "_distance" + std::to_string(distance);
        Check("free_field_audibility" + scenario,
              std::abs(inverse.ReportDistance(distance, 0.37f) - inverseGain), 1e-7, "callback reports 1/r");
        unattenuated.Process(input.data(), reference.data(), frames);
        inverse.Process(input.data(), attenuated.data(), frames);
        const double scale = (1 - blend) + blend * inverseGain;
        double peak = 0, error = 0;
        for (size_t i = 0; i < attenuated.size(); ++i)
        {
            Require(std::isfinite(reference[i]) && std::isfinite(attenuated[i]), "nonfinite distance output");
            peak = std::max(peak, std::abs(static_cast<double>(reference[i])));
            error = std::max(error, std::abs(attenuated[i] - reference[i] * scale));
        }
        Check("distance_after_effects" + scenario, peak > 0.01 ? error : 1.0, 2e-6,
              "scaled final stereo output with spatial blend and saturation");
    }

    Source toggle;
    toggle.Set(Spatializer::P_MOTION_SMOOTHING_MS, 0);
    toggle.Position(-4, 0, 0);
    const float legacyCallback = toggle.ReportDistance(4, 0.37f);
    Check("legacy_audio_source_gain_applied", std::abs(legacyCallback - 0.37f) +
          std::abs(toggle.Probe()[0] - 0.37f), 1e-7, "host rolloff applied once by DSP");
    toggle.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
    Check("free_field_applies_without_callback", std::abs(toggle.Probe()[0] - 0.25), 1e-7,
          "DSP uses geometry immediately when mode is enabled");
    toggle.ReportDistance(4, 0.125f);
    toggle.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 0);
    Check("legacy_gain_restored_on_disable", std::abs(toggle.Probe()[0] - 0.125), 1e-7,
          "latest host rolloff is restored");

    Source legacyHost(48000, 0x010300);
    legacyHost.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
    legacyHost.Position(-4, 0, 0);
    const float olderHostCallback = legacyHost.ReportDistance(4, 0.37f);
    Check("older_host_owns_distance_attenuation", std::abs(olderHostCallback - 0.25) +
          std::abs(legacyHost.Probe()[0] - 1), 1e-7, "legacy host receives callback gain without DSP applying it twice");

    Source nonStereo(48000, 0x010400);
    nonStereo.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
    nonStereo.Set(Spatializer::P_MULTIBAND, 1);
    nonStereo.Position(0, 4, 0);
    float mono[] = {0.5f, -0.25f};
    float stereo[4]{};
    nonStereo.Process(mono, stereo, 2, 1, 2);
    Check("mono_to_stereo_applies_distance",
          std::abs(stereo[0] - 0.125f) + std::abs(stereo[1]) +
          std::abs(stereo[2] + 0.0625f) + std::abs(stereo[3]), 1e-7, "attenuated channel mapping with zero padding");
    nonStereo.Process(mono, mono, 2, 1, 1);
    Check("in_place_mono_applies_distance", std::abs(mono[0] - 0.125f) + std::abs(mono[1] + 0.0625f), 1e-7,
          "mono passthrough still applies distance at the modern API boundary");
    nonStereo.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 0);
    nonStereo.Set(Spatializer::P_MOTION_SMOOTHING_MS, 0);
    nonStereo.ReportDistance(4, 0.5f);
    nonStereo.spatial.spatialblend = 0.5f;
    nonStereo.Process(mono, stereo, 2, 1, 2);
    Check("nonstereo_legacy_distance_gain", std::abs(stereo[0] - 0.09375f) + std::abs(stereo[2] + 0.046875f), 1e-7,
          "modern host rolloff applies with partial blend even without stereo effects");

    Source moving;
    moving.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
    moving.Set(Spatializer::P_MOTION_SMOOTHING_MS, 5);
    moving.Position(-1, 0, 0);
    moving.Probe();
    moving.Position(-4, 0, 0);
    double rampError = 0;
    for (int sample = 1; sample <= 240; ++sample)
    {
        const double output = moving.Probe()[0];
        Require(std::isfinite(output), "nonfinite distance ramp");
        rampError = std::max(rampError, std::abs(output - (1 - 0.75 * sample / 240)));
    }
    Check("distance_gain_ramps_across_blocks", rampError, 5e-6, "5 ms ramp at 48 kHz and unchanged target across blocks");
}

void LevelProbeChecks(CreateLevelProbe createProbe, DestroyLevelProbe destroyProbe, ReadLevelGrid readGrid,
    ReadLevelPoints readPoints)
{
    constexpr int side = 3;
    constexpr int cells = side * side * side;
    constexpr int frames = 256;
    constexpr float radius = 2;
    constexpr std::array<float, 3> center = {3, -1.5f, 7};
    std::array<float, cells> powers{};
    std::array<float, cells * 3> positions{};
    std::array<float, cells> selectedPowers{};
    float reportedCenter[3]{};
    std::uint32_t revision = 0;
    std::uint32_t selectedRevision = 0;
    const int token = createProbe();
    Require(token > 0, "level probe registration failed");
    Check("probe_before_dsp", readGrid(token, &revision, side, radius, reportedCenter, powers.data(), cells) != 0,
          0, "no synthetic level before actual audio is processed");
    Check("probe_rejects_short_output", readGrid(token, &revision, side, radius, reportedCenter, powers.data(), cells - 1) != -1,
          0, "grid API validates the output buffer");
    Check("probe_points_validate_count",
          readPoints(token, &selectedRevision, positions.data(), selectedPowers.data(), 0) != -1 ||
          readPoints(token, &selectedRevision, positions.data(), selectedPowers.data(), 2049) != -1,
          0, "the sparse API rejects counts outside its work budget");

    Source captured;
    std::vector<std::unique_ptr<Source>> reference;
    auto configure = [&](Source& source, float dx, float dy, float dz)
    {
        source.Position(center[0], center[1], center[2]);
        // Face the receivers along world +X. Translate each listener independently.
        auto* m = source.spatial.listenermatrix;
        m[0] = m[10] = 0;
        m[2] = 1;
        m[8] = -1;
        m[12] = center[2] + dz;
        m[13] = -(center[1] + dy);
        m[14] = -(center[0] + dx);
        source.spatial.spatialblend = 0.5f;
        source.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
        source.Set(Spatializer::P_MULTIBAND, 1);
        source.Set(Spatializer::P_MOTION_SMOOTHING_MS, 5);
        source.Set(Spatializer::P_GAIN, 1.75f);
        source.Set(Spatializer::P_BAND_GAIN_LOW_MID, 1.8f);
        source.Set(Spatializer::P_BAND_DRIVE_LOW_MID, 6);
        source.Set(Spatializer::P_BAND_WET_LOW_MID, 1);
    };
    configure(captured, 0, 0, 0);
    captured.Set(Spatializer::P_PROBE_TOKEN, static_cast<float>(token));
    for (int z = -1; z <= 1; ++z)
        for (int y = -1; y <= 1; ++y)
            for (int x = -1; x <= 1; ++x)
            {
                const size_t offset = reference.size() * 3;
                positions[offset] = center[0] + radius * x;
                positions[offset + 1] = center[1] + radius * y;
                positions[offset + 2] = center[2] + radius * z;
                reference.push_back(std::make_unique<Source>());
                configure(*reference.back(), radius * x, radius * y, radius * z);
            }

    std::array<float, frames * 2> input{}, output{};
    for (int n = 0; n < frames; ++n)
    {
        input[2 * n] = static_cast<float>(0.32 * std::sin(0.09 * n) + 0.27 * std::cos(0.78 * n));
        input[2 * n + 1] = static_cast<float>(0.11 * std::sin(0.32 * n) - 0.2 * std::cos(0.63 * n));
    }
    auto outputPower = [&]()
    {
        double sum = 0;
        for (double value : output)
            sum += value * value;
        return sum / output.size();
    };
    for (int block = 0; block < 2; ++block)
    {
        if (block == 1)
        {
            captured.Set(Spatializer::P_GAIN, 0.8f);
            captured.spatial.spatialblend = 1;
            for (auto& source : reference)
            {
                source->Set(Spatializer::P_GAIN, 0.8f);
                source->spatial.spatialblend = 1;
            }
        }
        captured.Process(input.data(), output.data(), frames);
        const double actualListenerPower = outputPower();
        Require(readGrid(token, &revision, side, radius, reportedCenter, powers.data(), cells) == 1,
            "new DSP block was not published to the probe");
        Require(readPoints(token, &selectedRevision, positions.data(), selectedPowers.data(), cells) == 1,
            "new DSP block was not available for independently selected probe points");
        double maximum = 0;
        double sparseMaximum = 0;
        for (int i = 0; i < cells; ++i)
        {
            reference[i]->Process(input.data(), output.data(), frames);
            Require(std::isfinite(powers[i]) && std::isfinite(selectedPowers[i]), "probe produced nonfinite power");
            maximum = std::max(maximum, std::abs(powers[i] - outputPower()));
            sparseMaximum = std::max(sparseMaximum, std::abs(selectedPowers[i] - outputPower()));
        }
        Check("probe_grid_matches_dsp_block_" + std::to_string(block), maximum, 1e-7,
            "27 independently rendered receivers with saturation and sample-wise gain and blend");
        Check("probe_selected_points_match_dsp_block_" + std::to_string(block), sparseMaximum, 1e-7,
            "world-space point list matches independent final outputs in caller order");
        Check("probe_center_matches_actual_listener_" + std::to_string(block),
            std::abs(powers[cells / 2] - actualListenerPower), 1e-7, "capture preserves the audible DSP output");
    }
    Check("probe_world_center", std::abs(reportedCenter[0] - center[0]) +
          std::abs(reportedCenter[1] - center[1]) + std::abs(reportedCenter[2] - center[2]), 0,
          "texture origin and measured samples describe the same audio block");
    Check("probe_read_once_per_block", readGrid(token, &revision, side, radius, reportedCenter, powers.data(), cells) != 0,
          0, "no new volume after a duplicate read");
    Check("probe_selected_points_read_once",
          readPoints(token, &selectedRevision, positions.data(), selectedPowers.data(), cells) != 0,
          0, "selected points require a fresh DSP snapshot");

    captured.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 0);
    captured.Process(input.data(), output.data(), frames);
    Check("probe_requires_free_field", readGrid(token, &revision, side, radius, reportedCenter, powers.data(), cells) != 0,
          0, "listener-specific Unity rolloff is unavailable at virtual receivers");

    destroyProbe(token);
    const int recycled = createProbe();
    captured.Set(Spatializer::P_FREE_FIELD_ATTENUATION, 1);
    captured.Process(input.data(), output.data(), frames);
    revision = 0;
    Check("probe_recycled_slot_rejects_old_source", recycled <= 0 || recycled == token ||
          readGrid(recycled, &revision, side, radius, reportedCenter, powers.data(), cells) != 0,
          0, "old audio instances cannot publish into a newly registered display");
    destroyProbe(recycled);
}

void AirAbsorptionChecks(CreateLevelProbe createProbe, DestroyLevelProbe destroyProbe, ReadLevelPoints readPoints)
{
    using namespace Spatializer;
    constexpr int frames = 1024;
    std::array<float, 2 * frames> input{}, full{}, dry{}, partial{}, bypass{};
    auto measure = [&](int rate, float frequency, float distance, float pressure, bool checkProbe,
                       float temperature = ReferenceTemperatureCelsius, float humidity = ReferenceHumidityPercent,
                       const std::string& suffix = "")
    {
        Source wet(rate), flat(rate), twoD(rate), mixed(rate);
        for (Source* source : { &wet, &flat, &twoD, &mixed })
        {
            source->Position(0, 0, distance);
            source->Set(P_FREE_FIELD_ATTENUATION, 1);
            source->Set(P_AIR_PRESSURE, pressure);
            source->Set(P_AIR_ABSORPTION, source != &flat);
        }
        twoD.spatial.spatialblend = 0;
        mixed.spatial.spatialblend = 0.5f;
        const int token = checkProbe ? createProbe() : 0;
        Require(!checkProbe || token > 0, "air absorption probe registration failed");
        wet.Set(P_PROBE_TOKEN, static_cast<float>(token));

        for (int block = 0; block < 6; ++block)
        {
            // Let the filters cache the default climate before changing it in place.
            if (block == 3)
            {
                for (Source* source : { &wet, &twoD, &mixed })
                {
                    source->Set(P_AIR_TEMPERATURE, temperature);
                    source->Set(P_AIR_HUMIDITY, humidity);
                }
            }
            for (int n = 0; n < frames; ++n)
                input[2 * n] = input[2 * n + 1] =
                    static_cast<float>(0.125 * std::sin(2 * Pi * frequency * (block * frames + n) / rate));
            wet.Process(input.data(), full.data(), frames);
            flat.Process(input.data(), bypass.data(), frames);
            twoD.Process(input.data(), dry.data(), frames);
            mixed.Process(input.data(), partial.data(), frames);
        }

        double wetPower = 0, bypassPower = 0, dryError = 0, mixedError = 0;
        for (size_t i = 0; i < full.size(); ++i)
        {
            wetPower += static_cast<double>(full[i]) * full[i];
            bypassPower += static_cast<double>(bypass[i]) * bypass[i];
            dryError = std::max(dryError, std::abs(static_cast<double>(dry[i]) - input[i]));
            const double expected = 0.5 * (dry[i] + full[i] * distance) * (0.5 + 0.5 / distance);
            mixedError = std::max(mixedError, std::abs(partial[i] - expected));
        }
        if (checkProbe)
        {
            const float listener[3] = { 0, 0, 0 };
            float power = 0;
            std::uint32_t revision = 0;
            const int status = readPoints(token, &revision, listener, &power, 1);
            destroyProbe(token);
            Require(status == 1, "air absorption probe block missing");
            Check("air_probe_matches_listener" + suffix, std::abs(power - wetPower / full.size()), 1e-8,
                "stationary probe with captured pre-roll and distance cache");
            Check("air_spatial_blend_zero" + suffix, dryError, 0, "2D stereo signal bypasses absorption exactly");
            Check("air_spatial_blend_half" + suffix, mixedError, 5e-7, "absorption applies to the 3D contribution only");
        }
        return 10 * std::log10(bypassPower / wetPower);
    };

    // Reference losses in dB from ISO 9613-1 at 20 C and 50% RH with a 29 m path.
    const double low = measure(48000, 1000, 30, ReferencePressureKPa, false);
    const double high = measure(48000, 8000, 30, ReferencePressureKPa, true);
    const double thinAir = measure(48000, 8000, 30, 20, false);
    measure(48000, 8000, 30.5f, ReferencePressureKPa, true,
        ReferenceTemperatureCelsius, ReferenceHumidityPercent, "_interpolated");
    const double cold = measure(48000, 8000, 30, ReferencePressureKPa, true, 0, ReferenceHumidityPercent, "_cold");
    const double dryAir = measure(48000, 8000, 30, ReferencePressureKPa, true, ReferenceTemperatureCelsius, 30, "_dry");
    Check("air_1khz_loss_db_error", std::abs(low - 0.135), 0.08, "shelf approximation at 101.325 kPa");
    Check("air_8khz_loss_db_error", std::abs(high - 3.053), 0.35, "shelf approximation at 101.325 kPa");
    Check("air_8khz_pressure_difference_db_error", std::abs((thinAir - high) - 0.731), 0.35,
        "lower pressure changes the modeled frequency response");
    // The fixed shelf fit at 8 kHz shifts as the ISO relaxation frequencies move with temperature.
    Check("air_8khz_temperature_difference_db_error", std::abs((cold - high) - 1.231), 0.5,
        "changing only temperature updates the existing filter");
    Check("air_8khz_humidity_difference_db_error", std::abs((dryAir - high) - 1.829), 0.35,
        "changing only humidity updates the existing filter");
    Check("air_reference_distance_transparent", std::abs(measure(48000, 8000, 1, 20, false)), 0,
        "exact bypass at the 1 m reference");
    Check("air_low_sample_rate_response", std::abs(measure(8000, 2000, 30, ReferencePressureKPa, false) - 0.287),
        0.1, "anchors clipped below Nyquist");

    Source source;
    source.Set(P_AIR_PRESSURE, -1);
    Check("air_pressure_minimum", std::abs(source.Get(P_AIR_PRESSURE) - 20), 0, "kPa lower bound");
    source.Set(P_AIR_PRESSURE, 200);
    Check("air_pressure_maximum", std::abs(source.Get(P_AIR_PRESSURE) - 120), 0, "kPa upper bound");
}

void OcclusionChecks()
{
    using namespace Spatializer;
    constexpr int frames = 4800;
    constexpr float thresholdPower = 1.0e-6f;
    std::vector<float> input(2 * frames), output(2 * frames);
    auto measure = [&](Source& source, float amplitude, int frequency, int channels = 2)
    {
        for (int frame = 0; frame < frames; ++frame)
        {
            const float sample = static_cast<float>(amplitude * std::sin(2 * Pi * frequency * frame / 48000));
            for (int channel = 0; channel < channels; ++channel)
                input[frame * channels + channel] = sample;
        }
        source.Process(input.data(), output.data(), frames, channels, channels);
        double sum = 0;
        for (int i = frames * channels / 2; i < frames * channels; ++i)
            sum += static_cast<double>(output[i]) * output[i];
        return sum / (frames * channels / 2);
    };

    Source source;
    const double bypass = measure(source, 0.0021f, 100);
    Check("occlusion_disabled_meter", source.Get(P_PRE_OCCLUSION_POWER), 0, "meter is opt-in");
    source.Set(P_OCCLUSION, 0);
    const double clear = measure(source, 0.0021f, 100);
    const float clearPower = source.Get(P_PRE_OCCLUSION_POWER);
    Check("occlusion_clear_passthrough", std::abs(clear - bypass), 0, "clear ray leaves the signal transparent");
    Check("occlusion_meter_above_threshold", clearPower > thresholdPower ? 0 : 1, 0, "direct-path RMS exceeds -60 dBFS");
    measure(source, 0.0019f, 100);
    Check("occlusion_meter_below_threshold", source.Get(P_PRE_OCCLUSION_POWER) < thresholdPower ? 0 : 1, 0,
        "direct-path RMS below -60 dBFS");

    source.Set(P_OCCLUSION, 1);
    const double blockedLow = measure(source, 0.0021f, 100);
    Check("occlusion_meter_excludes_wall", std::abs(source.Get(P_PRE_OCCLUSION_POWER) - clearPower), 1e-10,
        "wall filtering cannot latch the eligibility gate closed");
    Check("occlusion_broadband_db", std::abs(10 * std::log10(blockedLow / clear) + 12), 0.1,
        "low-frequency loss from the wall");
    const double blockedHigh = measure(source, 0.0021f, 8000);
    Check("occlusion_high_frequency_loss_db", 10 * std::log10(blockedHigh / blockedLow), -15,
        "blocked high frequencies are attenuated more than low frequencies");

    source.Set(P_OCCLUSION, 0);
    Check("occlusion_open_recovery", std::abs(measure(source, 0.0021f, 100) - clear), 1e-10,
        "unblocked output returns to its original level after interpolation");
    source.spatial.spatialblend = 0;
    const double dry = measure(source, 0.0021f, 8000);
    source.Set(P_OCCLUSION, 1);
    Check("occlusion_2d_bypass", std::abs(measure(source, 0.0021f, 8000) - dry), 0,
        "occlusion only processes the spatialized signal");

    Source mono;
    mono.Set(P_OCCLUSION, 0);
    const double clearMono = measure(mono, 0.0021f, 8000, 1);
    mono.Set(P_OCCLUSION, 1);
    const double blockedMono = measure(mono, 0.0021f, 8000, 1);
    Check("occlusion_mono_loss_db", 10 * std::log10(blockedMono / clearMono), -27,
        "mono fallback applies the wall gain and filter");
}

void OcclusionProbeChecks(CreateLevelProbe createProbe, DestroyLevelProbe destroyProbe,
    ReadOccludedLevelPoints readOccludedPoints)
{
    using namespace Spatializer;
    static constexpr int frames = 480;
    constexpr float positions[] = { 0, 0, 0, 0, 0, 0 };
    constexpr std::uint8_t blocked[] = { 0, 1 };
    const int token = createProbe();
    Require(token > 0, "occlusion probe registration failed");

    auto compare = [&](int frequency, bool airEnabled, float blend, const std::string& name)
    {
        Source clear, captured;
        for (Source* source : { &clear, &captured })
        {
            source->Position(0, 0, 30);
            source->Set(P_FREE_FIELD_ATTENUATION, 1);
            source->Set(P_AIR_ABSORPTION, airEnabled);
            source->spatial.spatialblend = blend;
        }
        captured.Set(P_OCCLUSION, 1);
        captured.Set(P_PROBE_TOKEN, static_cast<float>(token));

        std::array<float, 2 * frames> input{}, openOutput{}, blockedOutput{};
        for (int n = 0; n < frames; ++n)
            input[2 * n] = input[2 * n + 1] = static_cast<float>(0.25 * std::sin(2 * Pi * frequency * n / 48000));
        for (int block = 0; block < 8; ++block)
        {
            clear.Process(input.data(), openOutput.data(), frames);
            captured.Process(input.data(), blockedOutput.data(), frames);
        }

        std::uint32_t revision = 0;
        float powers[2]{};
        Require(readOccludedPoints(token, &revision, positions, blocked, powers, 2) == 1, "occlusion probe block missing");
        auto powerErrorDb = [](float probePower, const std::array<float, 2 * frames>& output)
        {
            double sum = 0;
            for (double sample : output)
                sum += sample * sample;
            return std::abs(10 * std::log10(probePower / (sum / output.size())));
        };
        Check("probe_clear_matches_dsp_" + name, powerErrorDb(powers[0], openOutput), 0.001,
            "an open probe remains clear while the actual listener is blocked");
        Check("probe_blocked_matches_dsp_" + name, powerErrorDb(powers[1], blockedOutput), 0.001,
            "a blocked probe measures the same filtered output as the listener in steady state");
    };
    compare(100, false, 1, "low");
    compare(8000, false, 1, "high");
    compare(8000, true, 1, "air_and_wall");
    compare(8000, true, 0.5f, "partial_blend");
    compare(8000, true, 0, "2d");
    destroyProbe(token);
}

void RegressionChecks()
{
    Source source;source.Pan(-1);source.Probe();source.Pan(1);
    source.Reset();auto out=source.Probe();
    Check("reset_snaps_to_target",std::abs(out[0])+std::abs(out[1]-1),1e-7,"no stale ramp after reset");
    source.Pan(-1);source.state.currdsptick+=100;out=source.Probe();
    Check("dsp_gap_snaps_to_target",std::abs(out[0]-1)+std::abs(out[1]),1e-7,"discontinuous synthetic DSP tick");
    source.Pan(1);source.state.samplerate=96000;out=source.Probe();
    Check("sample_rate_change_snaps",std::abs(out[0])+std::abs(out[1]-1),1e-7,"sample rate reinitialization");
    source.spatial.sourcematrix[12]=std::numeric_limits<float>::quiet_NaN();out=source.Probe();
    Check("invalid_transform_bypasses",std::abs(out[0]-1)+std::abs(out[1]-1),0,"safe stereo bypass");
    source.Pan(-1);out=source.Probe();
    Check("invalid_transform_recovers",std::abs(out[0]-1)+std::abs(out[1]),1e-7,"normal transform after bypass");
    float in[2]={0.25f,-0.25f},actual[2]{};
    source.Process(in,actual,1);
    Check("antiphase_stereo_cancels_at_blend1",std::abs(actual[0])+std::abs(actual[1]),0,"documents current stereo-to-mono mean; not a quality benefit");
    source.spatial.spatialblend=0;source.Reset();source.Process(in,actual,1);
    Check("blend0_preserves_stereo",std::abs(actual[0]-in[0])+std::abs(actual[1]-in[1]),0,"4-band off and unity output gain");
    float guard[2]={12,34};source.Process(in,guard,0);
    Check("zero_frames_preserves_output",std::abs(guard[0]-12)+std::abs(guard[1]-34),0,"zero-length callback");
    source.Process(in,actual,1,1,2);
    Check("unsupported_mono_safe_bypass",std::abs(actual[0]-in[0])+std::abs(actual[1]),0,"channel fallback");
    Source left,right;left.Pan(-1);right.Pan(1);
    const auto l=left.Probe(),r=right.Probe();
    Check("independent_source_states",std::abs(l[0]-1)+std::abs(l[1])+std::abs(r[0])+std::abs(r[1]-1),1e-7,"interleaved independent source callbacks");
    float sentinel[4]={1,2,3,4};
    Check("snapshot_short_buffer_rejected",snapshot(sentinel,4)==-1 && sentinel[0]==1 && sentinel[3]==4?0:1,0,"snapshot ABI bounds");
    // Finite out-of-order crossover requests must remain safe under stress.
    Source stress;stress.spatial.spatialblend=0;stress.Set(Spatializer::P_MULTIBAND,1);
    stress.Set(Spatializer::P_CROSSOVER_LOW,20000);stress.Set(Spatializer::P_CROSSOVER_MID,20);stress.Set(Spatializer::P_CROSSOVER_HIGH,20);
    std::vector<float> input(2048,0.1f),output(2048);int bad=0;
    for(int block=0;block<32;++block) {stress.Process(input.data(),output.data(),1024);for(float v:output) if(!std::isfinite(v)) ++bad;}
    Check("extreme_crossovers_finite",bad,0,"finite output with clamped out-of-order crossovers");
}

void FrequencyMeasurements()
{
    auto file=Csv("frequency_response.csv","sample_rate,frequency_hz,mode,warmup_frames,measurement_frames,input_amplitude,output_left_rms,gain_db,left_right_max_error,nonfinite_outputs");
    double neutralMaximum=0,channelMaximum=0;int allBad=0;
    for(int rate:{8000,16000,44100,48000,96000,192000}) for(int mode=-1;mode<4;++mode)
    {
        if(rate!=48000 && mode!=-1) continue;
        for(int frequency:{40,100,248,500,1000,2000,4000,6000,10000,16000})
        {
            if(frequency>=rate*0.45) continue;
            Source source(rate);source.spatial.spatialblend=0;source.Set(Spatializer::P_MULTIBAND,1);
            if(mode>=0) for(int b=0;b<4;++b) source.Set(Spatializer::P_BAND_GAIN_LOW+b,b==mode?1.f:0.f);
            const int warmup=rate/2,measured=rate/2,total=warmup+measured;
            std::vector<float> input(2048),output(2048);double sum=0,lr=0;int bad=0;
            for(int start=0;start<total;)
            {
                const int count=std::min(1024,total-start);
                for(int i=0;i<count;++i) input[2*i]=input[2*i+1]=static_cast<float>(0.125*std::sin(2*Pi*frequency*(start+i)/rate));
                source.Process(input.data(),output.data(),count);
                for(int i=0;i<count;++i) if(start+i>=warmup)
                {
                    sum+=static_cast<double>(output[2*i])*output[2*i];lr=std::max(lr,std::abs(static_cast<double>(output[2*i])-output[2*i+1]));
                    if(!std::isfinite(output[2*i])||!std::isfinite(output[2*i+1])) ++bad;
                }
                start+=count;
            }
            const double rms=std::sqrt(sum/measured),db=20*std::log10(std::max(rms/(0.125/std::sqrt(2.0)),1e-30));
            file<<rate<<','<<frequency<<','<<(mode<0?"neutral":"band_"+std::to_string(mode))<<','<<warmup<<','<<measured<<",0.125,"<<rms<<','<<db<<','<<lr<<','<<bad<<'\n';
            if(mode<0) neutralMaximum=std::max(neutralMaximum,std::abs(db));channelMaximum=std::max(channelMaximum,lr);allBad+=bad;
        }
    }
    Check("four_band_neutral_max_abs_db",neutralMaximum,0.005,"steady sine RMS; engineering regression tolerance not a perceptual threshold");
    Check("four_band_identical_channels",channelMaximum,0,"identical stereo inputs");
    Check("four_band_finite_outputs",allBad,0,"all frequency-response runs");
}

void Benchmark(int repeats,int blocks)
{
    auto file=Csv("benchmark.csv","multiband,moving,smoothing_ms,sources,sample_rate,block_frames,repeat,measured_blocks,mean_group_ms,p95_group_ms,max_group_ms,ns_per_source_frame,serial_wall_time_to_audio_duration_ratio,output_checksum");
    auto raw=Csv("benchmark_blocks.csv","multiband,moving,sources,block_frames,repeat,block_index,group_wall_time_ms");
    for(int blockFrames:{256,1024}) for(int count:{1,8,16,32}) for(int bands:{0,1}) for(int moving:{0,1})
    {
        std::vector<std::unique_ptr<Source>> sources;
        for(int s=0;s<count;++s)
        {
            auto source=std::make_unique<Source>();source->Set(Spatializer::P_MULTIBAND,static_cast<float>(bands));source->Set(Spatializer::P_MOTION_SMOOTHING_MS,5);source->Pan(0.2);sources.push_back(std::move(source));
        }
        std::vector<float> input(blockFrames*2),output(blockFrames*2);
        for(int n=0;n<blockFrames;++n) input[2*n]=input[2*n+1]=static_cast<float>(0.125*std::sin(2*Pi*1000*n/48000));
        for(int warmup=0;warmup<32;++warmup) for(auto& source:sources) source->Process(input.data(),output.data(),blockFrames);
        for(int repeat=0;repeat<repeats;++repeat)
        {
            std::vector<double> durations;durations.reserve(blocks);double checksum=0;
            for(int block=0;block<blocks;++block)
            {
                if(moving) for(int s=0;s<count;++s) sources[s]->Pan(std::sin((repeat*blocks+block)*0.13+s*0.1));
                // No allocation, logging, disk IO or input generation in the measured region.
                const auto start=std::chrono::steady_clock::now();
                for(auto& source:sources) source->Process(input.data(),output.data(),blockFrames);
                const auto stop=std::chrono::steady_clock::now();
                durations.push_back(std::chrono::duration<double,std::milli>(stop-start).count());
                checksum+=output[2*(blockFrames/3)];
            }
            double total=0;
            for(int b=0;b<blocks;++b) {total+=durations[b];raw<<bands<<','<<moving<<','<<count<<','<<blockFrames<<','<<repeat<<','<<b<<','<<durations[b]<<'\n';}
            std::sort(durations.begin(),durations.end());
            const double p95=durations[static_cast<size_t>(std::ceil(0.95*blocks))-1];
            benchmarkSink+=checksum;
            file<<bands<<','<<moving<<",5,"<<count<<",48000,"<<blockFrames<<','<<repeat<<','<<blocks<<','<<total/blocks<<','<<p95<<','<<durations.back()<<','<<total*1e6/(static_cast<double>(blocks)*blockFrames*count)<<','<<total/(1000.0*blocks*blockFrames/48000)<<','<<checksum<<'\n';
        }
    }
}

int wmain(int argc,wchar_t** argv)
{
    HMODULE library=nullptr;
    try
    {
        Require(argc==5,"usage: SpatializerEvaluation.exe dll output_directory repeats blocks");
        outputDirectory=fs::path(argv[2]);fs::create_directories(outputDirectory);
        checks=Csv("validations.csv","test,status,actual_error_or_failure_count,limit,detail");
        library=LoadLibraryW(argv[1]);Require(library!=nullptr,"LoadLibraryW failed");
        using GetDefinitions=int (AUDIO_CALLING_CONVENTION*)(UnityAudioEffectDefinition***);
        auto getDefinitions=reinterpret_cast<GetDefinitions>(GetProcAddress(library,"UnityGetAudioEffectDefinitions"));
        snapshot=reinterpret_cast<Snapshot>(GetProcAddress(library,"Spatializer_GetCurrentSpatialization"));
        auto createProbe = reinterpret_cast<CreateLevelProbe>(GetProcAddress(library, "Spatializer_CreateLevelProbe"));
        auto destroyProbe = reinterpret_cast<DestroyLevelProbe>(GetProcAddress(library, "Spatializer_DestroyLevelProbe"));
        auto readGrid = reinterpret_cast<ReadLevelGrid>(GetProcAddress(library, "Spatializer_ReadLevelProbeGrid"));
        auto readPoints = reinterpret_cast<ReadLevelPoints>(GetProcAddress(library, "Spatializer_ReadLevelProbePoints"));
        auto readOccludedPoints = reinterpret_cast<ReadOccludedLevelPoints>(
            GetProcAddress(library, "Spatializer_ReadLevelProbePointsWithOcclusion"));
        Require(getDefinitions && snapshot && createProbe && destroyProbe && readGrid && readPoints && readOccludedPoints,
            "required DLL exports missing");
        UnityAudioEffectDefinition** definitions=nullptr;const int count=getDefinitions(&definitions);
        for(int i=0;i<count;++i) if(std::strcmp(definitions[i]->name,"Demo Spatializer")==0) definition=definitions[i];
        Require(definition!=nullptr,"Demo Spatializer not found");
        Require(definition->create&&definition->release&&definition->process&&definition->reset&&definition->setfloatparameter&&definition->getfloatparameter,"required callbacks missing");
        std::cout<<"Subject: "<<definition->name<<"; API="<<definition->apiversion<<"; parameters="<<definition->numparameters<<"; MSVC="<<_MSC_FULL_VER<<'\n';
        ParameterChecks();std::cout<<"Parameter ABI and validation complete\n";
        GeometryChecks();StaticPanningChecks();std::cout<<"Geometry and static panning complete\n";
        MotionMeasurements();PartitionChecks();std::cout<<"Motion and partition measurements complete\n";
        AttenuationChecks();DistanceOutputChecks();LevelProbeChecks(createProbe, destroyProbe, readGrid, readPoints);
        AirAbsorptionChecks(createProbe, destroyProbe, readPoints);
        OcclusionChecks();
        OcclusionProbeChecks(createProbe, destroyProbe, readOccludedPoints);
        RegressionChecks();FrequencyMeasurements();std::cout<<"Attenuation and DSP regression complete\n";
        checks.flush();
        Benchmark(std::stoi(argv[3]),std::stoi(argv[4]));
        std::cout<<"Checks: "<<checkCount<<"; failures: "<<failures<<"; benchmark checksum: "<<benchmarkSink<<'\n';
        checks.close();FreeLibrary(library);return failures?1:0;
    }
    catch(const std::exception& e)
    {
        std::cerr<<"FATAL: "<<e.what()<<'\n';
        if(checks) {checks<<"fatal,FAIL,1,0,aborted; inspect execution.txt\n";checks.flush();}
        if(library) FreeLibrary(library);return 2;
    }
}

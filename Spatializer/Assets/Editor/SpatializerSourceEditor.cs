using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(SpatializerSource))]
[CanEditMultipleObjects]
internal sealed class SpatializerSourceEditor : SpatializerBandsEditor
{
    private SerializedProperty outputGain;
    private SerializedProperty fourBand;
    private SerializedProperty distanceAttenuation;
    private SerializedProperty airAbsorption;
    private SerializedProperty airPressure;
    private SerializedProperty overrideClimate;
    private SerializedProperty airTemperature;
    private SerializedProperty airHumidity;
    private SerializedProperty motionSmoothing;
    private bool showBands = true;
    private bool showPropagation = true;
    private bool showAdvanced;

    protected override void OnEnable()
    {
        outputGain = serializedObject.FindProperty("output.gain");
        fourBand = serializedObject.FindProperty("fourBand");
        InitializeBands(fourBand);
        distanceAttenuation = serializedObject.FindProperty("propagation.distanceAttenuation");
        airAbsorption = serializedObject.FindProperty("propagation.airAbsorption");
        airPressure = serializedObject.FindProperty("propagation.airPressure");
        overrideClimate = serializedObject.FindProperty("propagation.overrideTemperatureAndHumidity");
        airTemperature = serializedObject.FindProperty("propagation.airTemperature");
        airHumidity = serializedObject.FindProperty("propagation.airHumidity");
        motionSmoothing = serializedObject.FindProperty("advanced.motionSmoothingMs");
    }

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        EditorGUILayout.LabelField("Output", EditorStyles.boldLabel);
        EditorGUILayout.PropertyField(outputGain, new GUIContent("Output Gain", outputGain.tooltip));

        showBands = EditorGUILayout.Foldout(showBands, "4-Band", true);
        if (showBands)
        {
            if (targets.Length == 1)
                DrawBands();
            else
                DrawBandProperties();
        }

        showPropagation = EditorGUILayout.Foldout(showPropagation, "Propagation", true);
        if (showPropagation)
        {
            using (new EditorGUI.IndentLevelScope())
            {
                EditorGUILayout.PropertyField(distanceAttenuation);
                EditorGUILayout.PropertyField(airAbsorption);
                if (airAbsorption.boolValue || airAbsorption.hasMultipleDifferentValues)
                {
                    SpatializerDistanceAttenuationEditor.DrawAirSettings(
                        airPressure, overrideClimate, airTemperature, airHumidity);
                }
            }
        }

        showAdvanced = EditorGUILayout.Foldout(showAdvanced, "Advanced", true);
        if (showAdvanced)
        {
            using (new EditorGUI.IndentLevelScope())
                EditorGUILayout.PropertyField(motionSmoothing, new GUIContent("Motion Smoothing (ms)", motionSmoothing.tooltip));
        }
        serializedObject.ApplyModifiedProperties();
    }

    private void DrawBandProperties()
    {
        using (new EditorGUI.IndentLevelScope())
        {
            SerializedProperty bandProperty = fourBand.Copy();
            SerializedProperty end = bandProperty.GetEndProperty();
            for (bool hasProperty = bandProperty.NextVisible(true);
                hasProperty && !SerializedProperty.EqualContents(bandProperty, end);
                hasProperty = bandProperty.NextVisible(false))
            {
                EditorGUILayout.PropertyField(bandProperty, true);
            }
        }
    }
}

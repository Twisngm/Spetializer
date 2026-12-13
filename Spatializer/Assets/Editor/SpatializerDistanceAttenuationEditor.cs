using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(SpatializerDistanceAttenuation))]
[CanEditMultipleObjects]
internal sealed class SpatializerDistanceAttenuationEditor : Editor
{
    private const float StandardPressure = SpatializerDistanceAttenuation.ReferencePressureKPa;
    private const float MinimumPressurePercent = SpatializerDistanceAttenuation.MinimumPressureKPa / StandardPressure * 100f;
    private const float MaximumPressurePercent = SpatializerDistanceAttenuation.MaximumPressureKPa / StandardPressure * 100f;

    private static readonly GUIContent PressureLabel = new GUIContent("Air Pressure (%)",
        "Local absolute pressure as a percentage of standard atmospheric pressure. 100% = 101.325 kPa.");
    private static readonly GUIContent OverrideLabel = new GUIContent("Override Temperature / Humidity",
        "Use the settings below for air absorption. Off uses 20 °C and 50% relative humidity.");
    private static readonly GUIContent TemperatureLabel = new GUIContent("Temperature (°C)");
    private static readonly GUIContent HumidityLabel = new GUIContent("Relative Humidity (%)");

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        DrawPropertiesExcluding(serializedObject, "airPressure", "overrideTemperatureAndHumidity", "airTemperature", "airHumidity");
        DrawPressure(serializedObject.FindProperty("airPressure"));

        SerializedProperty overrideClimate = serializedObject.FindProperty("overrideTemperatureAndHumidity");
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
        {
            EditorGUILayout.PropertyField(overrideClimate, OverrideLabel);
            using (new EditorGUI.IndentLevelScope())
            using (new EditorGUI.DisabledScope(!overrideClimate.boolValue || overrideClimate.hasMultipleDifferentValues))
            {
                EditorGUILayout.PropertyField(serializedObject.FindProperty("airTemperature"), TemperatureLabel);
                EditorGUILayout.PropertyField(serializedObject.FindProperty("airHumidity"), HumidityLabel);
            }
        }

        serializedObject.ApplyModifiedProperties();
    }

    private static void DrawPressure(SerializedProperty pressure)
    {
        Rect rect = EditorGUILayout.GetControlRect();
        using (var property = new EditorGUI.PropertyScope(rect, PressureLabel, pressure))
        using (new EditorGUI.MixedValueScope(pressure.hasMultipleDifferentValues))
        using (var change = new EditorGUI.ChangeCheckScope())
        {
            float percent = EditorGUI.Slider(rect, property.content, pressure.floatValue / StandardPressure * 100f,
                MinimumPressurePercent, MaximumPressurePercent);
            if (change.changed)
                pressure.floatValue = Mathf.Clamp(percent / 100f * StandardPressure,
                    SpatializerDistanceAttenuation.MinimumPressureKPa, SpatializerDistanceAttenuation.MaximumPressureKPa);
        }
    }
}

using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(SpatializerDistanceAttenuation))]
[CanEditMultipleObjects]
internal sealed class SpatializerDistanceAttenuationEditor : Editor
{
    private static readonly GUIContent OverrideLabel = new GUIContent("Override Temperature / Humidity",
        "Use the settings below for air absorption. Off uses 20 °C and 50% relative humidity.");
    private static readonly GUIContent TemperatureLabel = new GUIContent("Temperature (°C)");
    private static readonly GUIContent HumidityLabel = new GUIContent("Relative Humidity (%)");

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        DrawPropertiesExcluding(serializedObject, "overrideTemperatureAndHumidity", "airTemperature", "airHumidity");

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
}

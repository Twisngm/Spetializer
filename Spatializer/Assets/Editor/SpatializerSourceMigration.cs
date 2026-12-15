using System;
using UnityEditor;
using UnityEngine;

internal static class SpatializerSourceMigration
{
    private const string MenuPath = "Tools/Spatializer/Migrate Selected Sources";
    private const string UndoName = "Migrate Spatializer Sources";
    private static readonly string[] BandNames = { "low", "lowMid", "highMid", "high" };

    [MenuItem(MenuPath, true)]
    private static bool CanMigrateSelection() =>
        !EditorApplication.isPlayingOrWillChangePlaymode && Array.Exists(Selection.gameObjects, HasLegacySettings);

    [MenuItem(MenuPath)]
    private static void MigrateSelection()
    {
        if (!CanMigrateSelection()) return;

        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(UndoName);
        int migrated = 0;
        try
        {
            foreach (GameObject source in Selection.gameObjects)
            {
                if (!HasLegacySettings(source)) continue;
                Migrate(source);
                migrated++;
            }
            Undo.CollapseUndoOperations(undoGroup);
            Debug.Log($"Migrated {migrated} spatializer source(s).");
        }
        catch (Exception exception)
        {
            Undo.RevertAllDownToGroup(undoGroup);
            Debug.LogException(exception);
        }
    }

    private static bool HasLegacySettings(GameObject source) =>
        source.scene.IsValid() && !EditorUtility.IsPersistent(source) &&
        (source.GetComponent<SpatializerGain>() != null || source.GetComponent<SpatializerBands>() != null ||
            source.GetComponent<SpatializerDistanceAttenuation>() != null);

    private static void Migrate(GameObject source)
    {
        SpatializerGain gain = source.GetComponent<SpatializerGain>();
        SpatializerBands bands = source.GetComponent<SpatializerBands>();
        SpatializerDistanceAttenuation distance = source.GetComponent<SpatializerDistanceAttenuation>();
        SpatializerSource destination = source.GetComponent<SpatializerSource>();
        bool added = destination == null;
        if (added)
            destination = Undo.AddComponent<SpatializerSource>(source);

        var settings = new SerializedObject(destination);
        if (added || gain != null)
        {
            settings.FindProperty("output.gain").floatValue = gain != null && gain.enabled
                ? new SerializedObject(gain).FindProperty("gain").floatValue
                : SpatializerSource.NativeOutputGain;
        }

        if (bands != null)
            CopyBands(bands, settings);
        if (distance != null)
            CopyPropagation(distance, settings.FindProperty("propagation"));

        settings.ApplyModifiedProperties();

        AudioSource audioSource = source.GetComponent<AudioSource>();
        if (!audioSource.spatialize && ((bands != null && bands.enabled) || (gain != null && gain.enabled)))
        {
            Undo.RecordObject(audioSource, UndoName);
            audioSource.spatialize = true;
            PrefabUtility.RecordPrefabInstancePropertyModifications(audioSource);
        }

        RemoveLegacy(gain);
        RemoveLegacy(bands);
        RemoveLegacy(distance);
    }

    private static void CopyBands(SpatializerBands bands, SerializedObject settings)
    {
        var legacy = new SerializedObject(bands);
        SerializedProperty fourBand = settings.FindProperty("fourBand");
        fourBand.FindPropertyRelative("enableFourBandProcessing").boolValue =
            bands.enabled && legacy.FindProperty("enableFourBandProcessing").boolValue;
        settings.FindProperty("advanced.motionSmoothingMs").floatValue = bands.enabled
            ? legacy.FindProperty("motionSmoothingMs").floatValue
            : SpatializerSource.DefaultMotionSmoothingMs;
        CopyFloats(legacy, fourBand, "lowCrossover", "midCrossover", "highCrossover");
        foreach (string bandName in BandNames)
        {
            SerializedProperty source = legacy.FindProperty(bandName);
            SerializedProperty band = fourBand.FindPropertyRelative(bandName);
            band.FindPropertyRelative("gain").floatValue = source.FindPropertyRelative("gain").floatValue;
            band.FindPropertyRelative("saturationDrive").floatValue = source.FindPropertyRelative("saturationDrive").floatValue;
            band.FindPropertyRelative("saturationWet").floatValue = source.FindPropertyRelative("saturationWet").floatValue;
        }
    }

    private static void CopyPropagation(SpatializerDistanceAttenuation distance, SerializedProperty propagation)
    {
        var legacy = new SerializedObject(distance);
        propagation.FindPropertyRelative("distanceAttenuation").intValue = (int)(distance.enabled
            ? SpatializerSource.DistanceAttenuation.FreeField
            : SpatializerSource.DistanceAttenuation.UnityRolloff);
        propagation.FindPropertyRelative("airAbsorption").boolValue =
            distance.enabled && legacy.FindProperty("airAbsorption").boolValue;
        propagation.FindPropertyRelative("overrideTemperatureAndHumidity").boolValue =
            legacy.FindProperty("overrideTemperatureAndHumidity").boolValue;
        CopyFloats(legacy, propagation, "airPressure", "airTemperature", "airHumidity");
    }

    private static void CopyFloats(SerializedObject source, SerializedProperty destination, params string[] fields)
    {
        foreach (string field in fields)
            destination.FindPropertyRelative(field).floatValue = source.FindProperty(field).floatValue;
    }

    private static void RemoveLegacy(MonoBehaviour component)
    {
        if (component == null) return;
        string name = component.GetType().Name;
        Undo.DestroyObjectImmediate(component);
        if (component != null)
            throw new InvalidOperationException($"Could not remove {name} from {component.gameObject.name}.");
    }
}

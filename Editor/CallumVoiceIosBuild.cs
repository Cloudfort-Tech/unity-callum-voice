#if UNITY_EDITOR && UNITY_IOS
using System.IO;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;

namespace Callum.Voice.Editor
{
    internal static class CallumVoiceIosBuild
    {
        [PostProcessBuild(100)]
        private static void ConfigureMicrophonePermission(BuildTarget target, string buildPath)
        {
            if (target != BuildTarget.iOS) return;
            string path = Path.Combine(buildPath, "Info.plist");
            var plist = new PlistDocument();
            plist.ReadFromFile(path);
            // iOS terminates an app that requests microphone permission without this
            // usage description. Preserve the application's own text when supplied.
            if (plist.root.values.TryGetValue("NSMicrophoneUsageDescription", out var existing)
                && !string.IsNullOrWhiteSpace(existing.AsString())) return;
            plist.root.SetString("NSMicrophoneUsageDescription", "Use the microphone to talk with other players in voice chat.");
            plist.WriteToFile(path);
        }
    }
}
#endif

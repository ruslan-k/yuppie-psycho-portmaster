using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace YuppieAudio
{
    internal static class OpenALNative
    {
        private const string LibName = "openal";

        public const int AL_NO_ERROR = 0;

        public const int AL_SOURCE_RELATIVE = 0x0202;
        public const int AL_POSITION = 0x1004;
        public const int AL_LOOPING = 0x1007;
        public const int AL_BUFFER = 0x1009;
        public const int AL_GAIN = 0x100A;
        public const int AL_ORIENTATION = 0x100F;
        public const int AL_SOURCE_STATE = 0x1010;
        public const int AL_INITIAL = 0x1011;
        public const int AL_PLAYING = 0x1012;
        public const int AL_PAUSED = 0x1013;
        public const int AL_STOPPED = 0x1014;
        public const int AL_BUFFERS_QUEUED = 0x1015;
        public const int AL_BUFFERS_PROCESSED = 0x1016;
        public const int AL_REFERENCE_DISTANCE = 0x1020;
        public const int AL_ROLLOFF_FACTOR = 0x1021;
        public const int AL_MAX_DISTANCE = 0x1023;

        public const int AL_FORMAT_MONO16 = 0x1101;
        public const int AL_FORMAT_STEREO16 = 0x1103;

        public const int AL_INVERSE_DISTANCE_CLAMPED = 0xD002;

        static OpenALNative()
        {
            NativeLibrary.SetDllImportResolver(typeof(OpenALNative).Assembly, ResolveOpenAL);
        }

        private static IntPtr ResolveOpenAL(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (libraryName != LibName)
                return IntPtr.Zero;

            string[] candidates = OperatingSystem.IsWindows()
                ? new[] { "openal.dll", "soft_oal.dll", "OpenAL32.dll" }
                : OperatingSystem.IsMacOS()
                    ? new[] { "libopenal.dylib", "/System/Library/Frameworks/OpenAL.framework/OpenAL" }
                    : new[] { "libopenal.so.1", "libopenal.so", "/usr/lib/libopenal.so.1", "/usr/lib/aarch64-linux-gnu/libopenal.so.1" };

            string baseDir = AppContext.BaseDirectory;
            foreach (var name in candidates)
            {
                if (NativeLibrary.TryLoad(name, assembly, searchPath, out IntPtr handle))
                    return handle;
                string localPath = Path.Combine(baseDir, name);
                if (File.Exists(localPath) && NativeLibrary.TryLoad(localPath, out handle))
                    return handle;
            }
            return IntPtr.Zero;
        }

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr alcOpenDevice(IntPtr deviceName);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool alcCloseDevice(IntPtr device);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr alcCreateContext(IntPtr device, IntPtr attrlist);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.I1)]
        public static extern bool alcMakeContextCurrent(IntPtr context);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alcDestroyContext(IntPtr context);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern int alGetError();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alDistanceModel(int distanceModel);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alListenerf(int param, float value);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alListener3f(int param, float v1, float v2, float v3);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alListenerfv(int param, float[] values);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alGenBuffers(int n, uint[] buffers);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alDeleteBuffers(int n, uint[] buffers);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern unsafe void alBufferData(uint buffer, int format, void* data, int size, int freq);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alGenSources(int n, uint[] sources);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alDeleteSources(int n, uint[] sources);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourcei(uint source, int param, int value);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourcef(uint source, int param, float value);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSource3f(uint source, int param, float v1, float v2, float v3);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alGetSourcei(uint source, int param, out int value);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourcePlay(uint source);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourcePause(uint source);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourceStop(uint source);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourceRewind(uint source);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourceQueueBuffers(uint source, int nb, uint[] buffers);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void alSourceUnqueueBuffers(uint source, int nb, uint[] buffers);
    }
}

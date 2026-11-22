using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace GorillaDesktop
{
    // Paylaşım için PC sesini yakalar ve yayıncıya verir.
    // Windows 10 2004+ / 11: "bu işlem hariç her şey" modu (process loopback, EXCLUDE) ile Gorilla Tag'in
    // kendi sesi (ve izlenen başka ekranların sesi) yakalanmaz, izleyenler oyun sesini iki kez duymaz.
    // Desteklenmiyorsa varsayılan çıkış cihazının bütün sesine (eski yöntem) geri düşer.
    internal sealed class ShareAudio : IDisposable
    {
        public volatile StreamPublisher Publisher;
        public string Mode { get; private set; } = "";

        private Thread thread;
        private volatile bool running;
        private readonly AutoResetEvent packetReady = new AutoResetEvent(false);
        private bool useEvent;

        public void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Loop) { IsBackground = true, Name = "GorillaDesktop.ShareAudio" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            thread?.Join(1000);
            thread = null;
        }

        public void Dispose() => Stop();

        private void Loop()
        {
            Com.CoInitializeEx(IntPtr.Zero, Com.COINIT_MULTITHREADED);
            IntPtr client = IntPtr.Zero;
            try
            {
                int rate = 48000, channels = 2, bits = 16;
                bool isFloat;
                useEvent = false;
                client = ActivateExcludingGame(out rate, out channels, out bits);
                isFloat = false;
                if (client != IntPtr.Zero)
                {
                    Mode = "PC sound without Gorilla Tag";
                }
                else
                {
                    client = ActivateDefaultDevice(out rate, out channels, out bits, out isFloat);
                    if (client == IntPtr.Zero) { Mode = "No sound"; return; }
                    Mode = "All PC sound";
                }
                Plugin.Log.LogInfo($"Paylaşım sesi: {Mode} ({rate} Hz, {channels} kanal, {bits} bit)");
                Capture(client, rate, channels, bits, isFloat);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Paylaşım sesi durdu: " + e.Message);
                Mode = "No sound";
            }
            finally
            {
                Com.Release(ref client);
                Com.CoUninitialize();
            }
        }

        // ---------------------------------------------------------------- yakalama döngüsü

        private void Capture(IntPtr client, int rate, int channels, int bits, bool isFloat)
        {
            var iidCapture = IID_IAudioCaptureClient;
            Com.Check(Com.Fn<GetServiceFn>(client, 14)(client, ref iidCapture, out var capture), "GetService");
            try
            {
                Com.Check(Com.Fn<Com.NoArgFn>(client, 10)(client), "Start");
                var getNext = Com.Fn<GetNextPacketSizeFn>(capture, 5);
                var getBuffer = Com.Fn<GetBufferFn>(capture, 3);
                var releaseBuffer = Com.Fn<ReleaseBufferFn>(capture, 4);
                var shorts = new short[0];
                var floats = new float[0];

                while (running)
                {
                    if (useEvent) packetReady.WaitOne(100);
                    else Thread.Sleep(5);
                    while (running && getNext(capture, out var packet) == 0 && packet > 0)
                    {
                        if (getBuffer(capture, out var data, out var frames, out var flags, IntPtr.Zero, IntPtr.Zero) < 0) break;
                        var publisher = Publisher;
                        if (publisher != null)
                        {
                            var silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                            var count = (int)frames * channels;
                            if (!silent && bits == 16)
                            {
                                if (shorts.Length < count) shorts = new short[count];
                                Marshal.Copy(data, shorts, 0, count);
                            }
                            else if (!silent && isFloat)
                            {
                                if (floats.Length < count) floats = new float[count];
                                Marshal.Copy(data, floats, 0, count);
                            }

                            for (var f = 0; f < frames; f++)
                            {
                                float l = 0f, r = 0f;
                                if (!silent)
                                {
                                    var i = f * channels;
                                    if (bits == 16) { l = shorts[i] / 32768f; r = channels > 1 ? shorts[i + 1] / 32768f : l; }
                                    else if (isFloat) { l = floats[i]; r = channels > 1 ? floats[i + 1] : l; }
                                }
                                publisher.PushAudio(l, r, rate);
                            }
                        }
                        releaseBuffer(capture, frames);
                    }
                }
                Com.Fn<Com.NoArgFn>(client, 11)(client); // Stop
            }
            finally
            {
                Com.Release(ref capture);
            }
        }

        // ---------------------------------------------------------------- Gorilla Tag hariç (process loopback)

        private IntPtr ActivateExcludingGame(out int rate, out int channels, out int bits)
        {
            rate = 48000; channels = 2; bits = 16;
            IntPtr operation = IntPtr.Zero, unknown = IntPtr.Zero, client = IntPtr.Zero;
            var parameters = Marshal.AllocHGlobal(12);
            var variant = Marshal.AllocHGlobal(24);
            var format = Marshal.AllocHGlobal(18);
            try
            {
                // AUDIOCLIENT_ACTIVATION_PARAMS { PROCESS_LOOPBACK, { pid, EXCLUDE_TARGET_PROCESS_TREE } }
                Marshal.WriteInt32(parameters, 0, 1);
                Marshal.WriteInt32(parameters, 4, Process.GetCurrentProcess().Id);
                Marshal.WriteInt32(parameters, 8, 1);

                // PROPVARIANT (VT_BLOB): vt @0, cbSize @8, pBlobData @16
                for (var i = 0; i < 24; i += 4) Marshal.WriteInt32(variant, i, 0);
                Marshal.WriteInt16(variant, 0, 65);
                Marshal.WriteInt32(variant, 8, 12);
                Marshal.WriteIntPtr(variant, 16, parameters);

                var handler = CompletionHandler.Instance;
                handler.Done.Reset();
                var iid = IID_IAudioClient;
                var hr = ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, variant, handler.Pointer, out operation);
                if (hr < 0) { Plugin.Log.LogInfo($"Oyun hariç ses desteklenmiyor (0x{hr:X8})"); return IntPtr.Zero; }
                if (!handler.Done.WaitOne(5000)) { Plugin.Log.LogInfo("Oyun hariç ses: zaman aşımı"); return IntPtr.Zero; }

                Com.Check(Com.Fn<GetActivateResultFn>(operation, 3)(operation, out var activateHr, out unknown), "GetActivateResult");
                if (activateHr < 0 || unknown == IntPtr.Zero) { Plugin.Log.LogInfo($"Oyun hariç ses açılamadı (0x{activateHr:X8})"); return IntPtr.Zero; }
                client = Com.QueryInterface(unknown, IID_IAudioClient);
                if (client == IntPtr.Zero) return IntPtr.Zero;

                // Bu modda GetMixFormat yok: biçimi biz veriyoruz (48 kHz stereo 16 bit PCM)
                Marshal.WriteInt16(format, 0, 1);            // WAVE_FORMAT_PCM
                Marshal.WriteInt16(format, 2, 2);            // kanal
                Marshal.WriteInt32(format, 4, 48000);        // örnekleme
                Marshal.WriteInt32(format, 8, 48000 * 4);    // bayt/sn
                Marshal.WriteInt16(format, 12, 4);           // blok
                Marshal.WriteInt16(format, 14, 16);          // bit
                Marshal.WriteInt16(format, 16, 0);
                const uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                                   AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                hr = Com.Fn<InitializeFn>(client, 3)(client, 0, flags, 2000000, 0, format, IntPtr.Zero);
                if (hr < 0)
                {
                    Plugin.Log.LogInfo($"Oyun hariç ses başlatılamadı (0x{hr:X8})");
                    Com.Release(ref client);
                    return IntPtr.Zero;
                }
                // Bu modda paketler olay ile haber verilir
                Com.Check(Com.Fn<SetEventHandleFn>(client, 13)(client, packetReady.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
                useEvent = true;
                var result = client;
                client = IntPtr.Zero;
                return result;
            }
            catch (Exception e)
            {
                Plugin.Log.LogInfo("Oyun hariç ses kullanılamıyor: " + e.Message);
                return IntPtr.Zero;
            }
            finally
            {
                Com.Release(ref client);
                Com.Release(ref unknown);
                Com.Release(ref operation);
                Marshal.FreeHGlobal(parameters);
                Marshal.FreeHGlobal(variant);
                Marshal.FreeHGlobal(format);
            }
        }

        // ---------------------------------------------------------------- yedek: bütün PC sesi

        private static IntPtr ActivateDefaultDevice(out int rate, out int channels, out int bits, out bool isFloat)
        {
            rate = 48000; channels = 2; bits = 32; isFloat = true;
            IntPtr enumerator = IntPtr.Zero, device = IntPtr.Zero, client = IntPtr.Zero, format = IntPtr.Zero;
            try
            {
                enumerator = AudioDevices.CreateEnumerator();
                device = AudioDevices.GetDefault(enumerator, AudioDevices.eMultimedia);
                if (device == IntPtr.Zero) return IntPtr.Zero;
                var iidClient = IID_IAudioClient;
                Com.Check(Com.Fn<DeviceActivateFn>(device, 3)(device, ref iidClient, Com.CLSCTX_ALL, IntPtr.Zero, out client), "Activate");
                Com.Check(Com.Fn<Com.OutPtrFn>(client, 8)(client, out format), "GetMixFormat");
                channels = (ushort)Marshal.ReadInt16(format, 2);
                rate = Marshal.ReadInt32(format, 4);
                bits = (ushort)Marshal.ReadInt16(format, 14);
                isFloat = bits == 32; // paylaşılan modda karışım biçimi 32 bit float olur
                Com.Check(Com.Fn<InitializeFn>(client, 3)(client, 0, AUDCLNT_STREAMFLAGS_LOOPBACK, 2000000, 0, format, IntPtr.Zero), "Initialize");
                var result = client;
                client = IntPtr.Zero;
                return result;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("PC sesi yakalanamadı: " + e.Message);
                return IntPtr.Zero;
            }
            finally
            {
                if (format != IntPtr.Zero) Com.CoTaskMemFree(format);
                Com.Release(ref client);
                Com.Release(ref device);
                Com.Release(ref enumerator);
            }
        }

        // ---------------------------------------------------------------- COM tamamlama nesnesi

        // ActivateAudioInterfaceAsync bir IActivateAudioInterfaceCompletionHandler ister. Elle bir vtable kurarız;
        // nesne hiç silinmez (tek örnek), sayaçlar sabittir. IAgileObject de desteklenir (her thread'den çağrılabilir).
        private sealed class CompletionHandler
        {
            public static readonly CompletionHandler Instance = new CompletionHandler();
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public readonly IntPtr Pointer;

            private readonly QueryInterfaceFn qi;
            private readonly RefFn addRef, release;
            private readonly CompletedFn completed;

            private static readonly Guid IID_IUnknown = new Guid("00000000-0000-0000-C000-000000000046");
            private static readonly Guid IID_IAgileObject = new Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
            private static readonly Guid IID_Handler = new Guid("41D949AB-9862-444A-80F6-C261334DA5EB");

            private CompletionHandler()
            {
                qi = QueryInterface;
                addRef = _ => 1;
                release = _ => 1;
                completed = (self, op) => { Done.Set(); return 0; };

                var vtable = Marshal.AllocHGlobal(IntPtr.Size * 4);
                Marshal.WriteIntPtr(vtable, 0, Marshal.GetFunctionPointerForDelegate(qi));
                Marshal.WriteIntPtr(vtable, IntPtr.Size, Marshal.GetFunctionPointerForDelegate(addRef));
                Marshal.WriteIntPtr(vtable, IntPtr.Size * 2, Marshal.GetFunctionPointerForDelegate(release));
                Marshal.WriteIntPtr(vtable, IntPtr.Size * 3, Marshal.GetFunctionPointerForDelegate(completed));
                Pointer = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(Pointer, vtable);
            }

            private int QueryInterface(IntPtr self, ref Guid iid, out IntPtr obj)
            {
                if (iid == IID_IUnknown || iid == IID_IAgileObject || iid == IID_Handler)
                {
                    obj = self;
                    return 0;
                }
                obj = IntPtr.Zero;
                return unchecked((int)0x80004002); // E_NOINTERFACE
            }

            [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterfaceFn(IntPtr self, ref Guid iid, out IntPtr obj);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate uint RefFn(IntPtr self);
            [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CompletedFn(IntPtr self, IntPtr operation);
        }

        [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int ActivateAudioInterfaceAsync(string deviceInterfacePath, ref Guid riid, IntPtr activationParams,
            IntPtr completionHandler, out IntPtr activationOperation);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetActivateResultFn(IntPtr self, out int activateResult, out IntPtr activatedInterface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DeviceActivateFn(IntPtr self, ref Guid iid, int ctx, IntPtr p, out IntPtr iface);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int InitializeFn(IntPtr self, int share, uint flags, long buffer, long period, IntPtr format, IntPtr session);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetEventHandleFn(IntPtr self, IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetServiceFn(IntPtr self, ref Guid iid, out IntPtr service);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetNextPacketSizeFn(IntPtr self, out uint frames);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetBufferFn(IntPtr self, out IntPtr data, out uint frames, out uint flags, IntPtr devicePos, IntPtr qpcPos);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseBufferFn(IntPtr self, uint frames);

        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
        private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    }
}

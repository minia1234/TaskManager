using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace TaskMonitor;

internal enum SignState { Pending, Signed, Unsigned, Invalid }

// 실행 파일의 디지털 서명 확인. 파일 안의 서명(Authenticode)을 먼저 보고, 없으면 Windows 카탈로그(시스템 파일 대부분)를 찾는다.
// 확인은 파일마다 수십 ms가 걸려서 백그라운드 스레드 하나가 경로별로 한 번만 하고, 결과를 캐시한다.
// 인증서 해지 확인은 끈다(인터넷으로 아무것도 보내지 않는다는 원칙). 그래서 해지된 인증서는 잡지 못한다.
internal static class Signatures
{
    private static readonly ConcurrentDictionary<string, SignState> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly BlockingCollection<string> Queue = new();
    private static int _started;

    // 아직 확인 전이면 Pending을 돌려주고 확인을 예약한다.
    public static SignState Get(string path)
    {
        if (path.Length == 0)
        {
            return SignState.Pending;
        }

        if (Cache.TryGetValue(path, out var state))
        {
            return state;
        }

        if (Cache.TryAdd(path, SignState.Pending))
        {
            StartWorker();
            Queue.Add(path);
        }

        return SignState.Pending;
    }

    public static string Label(SignState state) => Strings.Localize(state switch
    {
        SignState.Signed => "서명됨",
        SignState.Unsigned => "서명 없음",
        SignState.Invalid => "서명 문제",
        _ => "확인 중",
    });

    private static void StartWorker()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        new Thread(() =>
        {
            foreach (var path in Queue.GetConsumingEnumerable())
            {
                SignState state;
                try
                {
                    state = Verify(path);
                }
                catch (Exception)
                {
                    state = SignState.Pending; // 파일을 못 읽은 것이라 서명 없음으로 단정하지 않는다.
                }

                Cache[path] = state;
            }
        })
        { IsBackground = true, Name = "TaskMonitor signatures", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private const uint TrustENoSignature = 0x800B0100;
    private const uint TrustESubjectFormUnknown = 0x800B0003;
    private const uint TrustEProviderUnknown = 0x800B0001;
    private const uint CertEExpired = 0x800B0101;

    // 자체 검증에서 바로 부를 수 있게 internal로 둔다.
    internal static SignState Verify(string path)
    {
        uint result = VerifyEmbedded(path);
        if (result == 0 || result == CertEExpired)
        {
            // 만료는 서명 당시에는 유효했다는 뜻이라(타임스탬프 없는 옛 프로그램에 흔하다) 서명됨으로 본다.
            return SignState.Signed;
        }

        if (result is TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown)
        {
            return InCatalog(path) ? SignState.Signed : SignState.Unsigned;
        }

        // 파일을 열 수 없는 오류(없음·접근 거부·공유 위반 등 0x8007xxxx, CRYPT_E_FILE_ERROR)는 서명 문제가 아니므로 미확인으로 둔다.
        if ((result & 0xFFFF0000) == 0x80070000 || result == 0x80092003)
        {
            return SignState.Pending;
        }

        // 내용이 바뀌었거나(BAD_DIGEST) 믿을 수 없는 루트 등 서명이 있지만 맞지 않는 경우
        return SignState.Invalid;
    }

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private static uint VerifyEmbedded(string path)
    {
        var file = new WintrustFileInfo { Size = (uint)Marshal.SizeOf<WintrustFileInfo>(), FilePath = path };
        IntPtr filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WintrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(file, filePtr, false);
            var data = new WintrustData
            {
                Size = (uint)Marshal.SizeOf<WintrustData>(),
                UiChoice = 2,             // WTD_UI_NONE
                RevocationChecks = 0,     // WTD_REVOKE_NONE
                UnionChoice = 1,          // WTD_CHOICE_FILE
                Union = filePtr,
                StateAction = 0,          // WTD_STATEACTION_IGNORE
                ProvFlags = 0x10 | 0x1000, // WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL
            };
            var action = GenericVerifyV2;
            return unchecked((uint)WinVerifyTrust(new IntPtr(-1), ref action, ref data));
        }
        finally
        {
            Marshal.DestroyStructure<WintrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    // 파일 해시가 설치된 시스템 카탈로그에 있으면 Windows가 서명한 파일이다. SHA256 카탈로그를 먼저, 옛 SHA1 카탈로그를 다음에 본다.
    private static bool InCatalog(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        foreach (var algorithm in new[] { "SHA256", null })
        {
            if (!CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr.Zero, algorithm, IntPtr.Zero, 0))
            {
                continue;
            }

            try
            {
                uint size = 0;
                CryptCATAdminCalcHashFromFileHandle2(admin, handle.DangerousGetHandle(), ref size, null, 0);
                if (size == 0)
                {
                    continue;
                }

                var hash = new byte[size];
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, handle.DangerousGetHandle(), ref size, hash, 0))
                {
                    continue;
                }

                IntPtr catalog = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, IntPtr.Zero);
                if (catalog != IntPtr.Zero)
                {
                    CryptCATAdminReleaseCatalogContext(admin, catalog, 0);
                    return true;
                }
            }
            finally
            {
                CryptCATAdminReleaseContext(admin, 0);
            }
        }

        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WintrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WintrustData
    {
        public uint Size;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr Union;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvFlags;
        public uint UiContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WintrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptCATAdminAcquireContext2(out IntPtr admin, IntPtr subsystem, string? hashAlgorithm, IntPtr strongHashPolicy, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr admin, IntPtr file, ref uint hashSize, byte[]? hash, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr admin, byte[] hash, uint hashSize, uint flags, IntPtr previous);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminReleaseCatalogContext(IntPtr admin, IntPtr catalog, uint flags);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern bool CryptCATAdminReleaseContext(IntPtr admin, uint flags);
}

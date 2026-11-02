using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using SmartTrack.ClientCore.Dispatch;
using SmartTrack.MxSdkCheck;

namespace SmartTrack.ClientCore.Tests;

/// <summary>
/// The B1 check's runner, against recording doubles. These test the check program only: a double never
/// stands in for B1, which needs MX Component installed (tools/SmartTrack.MxSdkCheck/README.md).
/// </summary>
public class MxSdkCheckRunnerTests
{
    private const string Clsid = "{11111111-2222-3333-4444-555555555555}";

    private sealed class Registrations(bool sixtyFourBitProcess, bool registered) : IComRegistrationSource
    {
        public bool IsWindows => true;

        public bool Is64BitProcess => sixtyFourBitProcess;

        public ComClassRegistration? Find(string progId, bool sixtyFourBitView) =>
            registered && progId == "ActUtlType.ActUtlType" && sixtyFourBitView == sixtyFourBitProcess ? new(Clsid, true, "Apartment") : null;
    }

    private sealed class RecordingTarget : IB1Target
    {
        public List<string> Calls { get; } = [];

        public Action OnSet { get; set; } = () => { };

        public int ReadBack { get; set; } = 1;

        public int ReleaseThread { get; set; } = 7;

        public (int ThreadId, string Apartment) Owner() { Calls.Add("owner"); return (7, "STA"); }

        public int SetLogicalStationNumber(int value) { Calls.Add($"set {value}"); OnSet(); return 7; }

        public (int Value, int ThreadId) GetLogicalStationNumber() { Calls.Add("get"); return (ReadBack, 7); }

        public int Release() { Calls.Add("release"); return ReleaseThread; }

        public void End() => Calls.Add("end");
    }

    private sealed class Host(bool sixtyFour = false, bool registered = true) : IB1Host
    {
        public RecordingTarget Target { get; } = new();

        public Func<IB1Target>? Create { get; set; }

        public TypeLibDescription Library { get; set; } = Matching;

        public ProcessFacts Process { get; } = new(sixtyFour, sixtyFour ? "X64" : "X86", "X64", "test OS", "test runtime", 1, null, "TEST");

        public IComRegistrationSource Registrations { get; } = new Registrations(sixtyFour, registered);

        public ComDetails Details(string progId) => new(progId,
        [
            View("32-bit view", registered && !sixtyFour && progId == "ActUtlType.ActUtlType"),
            View("64-bit view", registered && sixtyFour && progId == "ActUtlType.ActUtlType"),
        ]);

        public IReadOnlyList<string> InstalledProducts() => [];

        public TypeLibDescription ReadTypeLibrary(string path, Guid clsid) => Library;

        public IB1Target CreateTarget(string progId)
        {
            Target.Calls.Add("create " + progId);
            return Create?.Invoke() ?? Target;
        }

        private static ViewDetails View(string name, bool present) => present
            ? new(name, Clsid, null, "ActUtlType.ActUtlType.1", "ActUtlType.ActUtlType", "1.0", false, @"C:\test\ActUtlType.dll", "Apartment", null,
                "{AAAAAAAA-0000-0000-0000-000000000000}", [new("1.0", "test library", @"C:\test\act32.tlb", @"C:\test\act64.tlb")], null)
            : new(name, null, null, null, null, null, false, null, null, null, null, [], null);
    }

    private static TypeLibMember M(string name, string kind, string signature) => new(name, kind, 1, signature, signature);

    private static TypeLibDescription Library(params TypeLibMember[] members) => new(
        @"C:\test\act32.tlb", "test library", "{AAAAAAAA-0000-0000-0000-000000000000}", "1.0", "ActUtlType", false,
        [new("IActUtlType", "{BBBBBBBB-0000-0000-0000-000000000000}", "DISPATCH", true, true, false, members)]);

    private static readonly TypeLibDescription Matching = Library(
        M("ActLogicalStationNumber", "put", "(I4) -> void"), M("ActLogicalStationNumber", "get", "() -> I4"),
        M("Open", "method", "() -> I4"), M("SetDevice", "method", "(BSTR, I4) -> I4"), M("GetDevice", "method", "(BSTR, out I4) -> I4"),
        M("Close", "method", "() -> I4"));

    private static B1Report Run(Host host, int timeoutMilliseconds = 5000) =>
        new B1Check(host, TimeSpan.FromMilliseconds(timeoutMilliseconds)).Run();

    private static StepResult Step(B1Report report, char number) => report.Steps.Single(s => s.Step[0] == number);

    [Theory]
    [InlineData(false, false)]   // not installed
    [InlineData(true, true)]     // installed, but this is a 64-bit process: B1 is for the x86 deployment
    public void Without_an_x86_registration_b1_is_not_executed_and_nothing_is_created(bool sixtyFour, bool registered)
    {
        var host = new Host(sixtyFour, registered);

        var report = Run(host);

        Assert.Equal(2, report.ExitCode);
        Assert.False(report.Executed);
        Assert.StartsWith("B1 NOT EXECUTED", report.Summary[0], StringComparison.Ordinal);
        Assert.Contains(report.Summary, s => s.StartsWith("This is not a pass", StringComparison.Ordinal));
        Assert.Empty(host.Target.Calls);   // nothing created, set or released
        Assert.All("45678", n => Assert.Equal(StepStatus.NotRun, Step(report, n).Status));
        Assert.Contains(sixtyFour ? "x86" : "not installed", Step(report, '4').Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void With_an_x86_registration_only_create_set_read_and_release_run_in_order_on_the_sta_thread()
    {
        var host = new Host();

        var report = Run(host);

        Assert.Equal(["create ActUtlType.ActUtlType", "owner", "set 1", "get", "release", "end"], host.Target.Calls);
        Assert.All(report.Steps, s => Assert.Equal(StepStatus.Ok, s.Status));
        Assert.All(report.Signatures, s => Assert.Equal("MATCH", s.Verdict));
        Assert.Equal(0, report.ExitCode);
        Assert.True(report.Executed);
        Assert.Contains(report.Summary, s => s.StartsWith("Owner / independent review", StringComparison.Ordinal));
        Assert.Contains(report.Summary, s => s.Contains("message loop", StringComparison.Ordinal) && s.Contains("B2", StringComparison.Ordinal));
        Assert.Equal(["Open", "SetDevice", "Close"], report.Signatures.Where(s => !s.CalledByB1).Select(s => s.Member));
    }

    [Fact]
    public void A_failing_set_is_reported_with_its_hresult_and_the_object_is_still_released_on_its_thread()
    {
        var host = new Host();
        host.Target.OnSet = () => throw new COMException("synthetic: property put failed", unchecked((int)0x80020003));

        var report = Run(host);

        Assert.Equal(StepStatus.Failed, Step(report, '5').Status);
        Assert.Contains("0x80020003", Step(report, '5').Error, StringComparison.Ordinal);
        Assert.Equal(StepStatus.NotRun, Step(report, '6').Status);
        Assert.Equal(StepStatus.Ok, Step(report, '7').Status);
        Assert.Equal(["create ActUtlType.ActUtlType", "owner", "set 1", "release", "end"], host.Target.Calls);
        Assert.Equal(1, report.ExitCode);
    }

    [Fact]
    public void A_wrong_read_back_or_a_release_on_another_thread_fails()
    {
        var host = new Host();
        host.Target.ReadBack = 0;
        host.Target.ReleaseThread = 8;

        var report = Run(host);

        Assert.Equal(StepStatus.Failed, Step(report, '6').Status);
        Assert.Equal(StepStatus.Failed, Step(report, '7').Status);
        Assert.Equal(1, report.ExitCode);
    }

    [Fact]
    public void A_creation_that_fails_creates_nothing_more_and_releases_nothing()
    {
        var host = new Host { Create = () => throw new COMException("synthetic: class not registered", unchecked((int)0x80040154)) };

        var report = Run(host);

        Assert.Equal(StepStatus.Failed, Step(report, '4').Status);
        Assert.Contains("0x80040154", Step(report, '4').Error, StringComparison.Ordinal);
        Assert.All("567", n => Assert.Equal(StepStatus.NotRun, Step(report, n).Status));
        Assert.Equal(["create ActUtlType.ActUtlType"], host.Target.Calls);
        Assert.Equal(1, report.ExitCode);
    }

    [Fact]
    public void A_step_that_does_not_return_stops_the_check_with_the_state_unknown()
    {
        using var hang = new ManualResetEventSlim(false);
        var host = new Host();
        host.Create = () => { hang.Wait(TimeSpan.FromSeconds(30)); return host.Target; };

        var report = Run(host, timeoutMilliseconds: 200);

        Assert.Equal(StepStatus.TimedOut, Step(report, '4').Status);
        Assert.All("5678", n => Assert.Contains("state is unknown", Step(report, n).Detail, StringComparison.Ordinal));
        Assert.Equal(3, report.ExitCode);
        Assert.StartsWith("B1 INCOMPLETE", report.Summary[0], StringComparison.Ordinal);
        Assert.Equal(["create ActUtlType.ActUtlType"], host.Target.Calls);   // never set, released or ended behind it
        hang.Set();
    }

    [Fact]
    public void Declarations_that_differ_from_the_binding_are_reported_never_passed()
    {
        var host = new Host
        {
            Library = Library(
                M("ActLogicalStationNumber", "var", "get/put I4"),       // a dispinterface property: compared as get and put
                M("Open", "method", "() -> I4"),
                M("SetDevice", "method", "(BSTR, I2) -> I4")),           // different; Close missing
        };

        var report = Run(host);
        string Verdict(string member, string kind) => report.Signatures.Single(s => s.Member == member && s.Kind == kind).Verdict;

        Assert.Equal("MATCH", Verdict("ActLogicalStationNumber", "put"));
        Assert.Equal("MATCH", Verdict("ActLogicalStationNumber", "get"));
        Assert.Equal("MATCH", Verdict("Open", "method"));
        Assert.Equal("DIFFERENT", Verdict("SetDevice", "method"));
        Assert.Equal("NOT FOUND", Verdict("Close", "method"));
        Assert.Equal(1, report.ExitCode);
        Assert.StartsWith("B1 EXECUTED WITH FAILURES OR DIFFERENCES", report.Summary[0], StringComparison.Ordinal);
    }
}

/// <summary>
/// The B1 boundary, read from the built check program's metadata and IL: what it cannot call, whatever the
/// machine it runs on. And its type library reader on a real Windows type library, and the program run as a process.
/// </summary>
public class MxSdkCheckBoundaryTests
{
    private const string Dispatch = "SmartTrack.ClientCore.Dispatch.";

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    private static string CheckAssembly()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "SmartTrack.MxSdkCheck.dll");
        Assert.True(File.Exists(path), $"The B1 check was not built: {path}");
        return path;
    }

    private sealed record Use(string ContainingType, string Opcode, string Target);

    /// <summary>Every member reference, string literal and import of the check program, and where each is used.</summary>
    private sealed class Scan
    {
        public List<Use> Uses { get; } = [];

        public List<(string Type, string Member, int Parameters)> MemberReferences { get; } = [];

        public List<string> TypeReferences { get; } = [];

        public List<string> AssemblyReferences { get; } = [];

        public List<(string Module, string Name)> Imports { get; } = [];

        public static Scan Of(string path)
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var md = pe.GetMetadataReader();
            var scan = new Scan();

            scan.AssemblyReferences.AddRange(md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)));
            scan.TypeReferences.AddRange(md.TypeReferences.Select(h => TypeName(md, h)));
            foreach (var handle in md.MemberReferences)
            {
                var reference = md.GetMemberReference(handle);
                scan.MemberReferences.Add((Parent(md, reference.Parent), md.GetString(reference.Name), Parameters(md, reference.Signature)));
            }

            foreach (var typeHandle in md.TypeDefinitions)
            {
                var type = md.GetTypeDefinition(typeHandle);
                var outer = Outermost(md, typeHandle);
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = md.GetMethodDefinition(methodHandle);
                    var import = method.GetImport();
                    if (!import.Module.IsNil)
                    {
                        scan.Imports.Add((md.GetString(md.GetModuleReference(import.Module).Name), md.GetString(import.Name)));
                    }

                    if (method.RelativeVirtualAddress == 0)
                    {
                        continue;
                    }

                    var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILReader();
                    foreach (var (op, token) in Instructions(ref il))
                    {
                        if (op.OperandType == OperandType.InlineString)
                        {
                            scan.Uses.Add(new(outer, "ldstr", md.GetUserString((UserStringHandle)MetadataTokens.Handle(token))));
                        }
                        else if (op.OperandType is OperandType.InlineMethod or OperandType.InlineTok)
                        {
                            scan.Uses.Add(new(outer, op.Name!, Member(md, MetadataTokens.EntityHandle(token))));
                        }
                    }
                }
            }

            return scan;
        }

        private static List<(OpCode Op, int Token)> Instructions(ref BlobReader il)
        {
            var list = new List<(OpCode, int)>();
            while (il.RemainingBytes > 0)
            {
                int value = il.ReadByte();
                if (value == 0xFE)
                {
                    value = 0xFE00 | il.ReadByte();
                }

                var op = OpCodesByValue[unchecked((short)value)];
                var token = 0;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        il.ReadByte();
                        break;
                    case OperandType.InlineVar:
                        il.ReadInt16();
                        break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        il.ReadInt64();
                        break;
                    case OperandType.InlineSwitch:
                        var count = il.ReadInt32();
                        for (var i = 0; i < count; i++)
                        {
                            il.ReadInt32();
                        }

                        break;
                    case OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineString or OperandType.InlineTok
                        or OperandType.InlineType or OperandType.InlineSig:
                        token = il.ReadInt32();
                        break;
                    default:   // InlineI, InlineBrTarget, ShortInlineR
                        il.ReadInt32();
                        break;
                }

                list.Add((op, token));
            }

            return list;
        }

        private static string Member(MetadataReader md, EntityHandle handle) => handle.Kind switch
        {
            HandleKind.MemberReference => $"{Parent(md, md.GetMemberReference((MemberReferenceHandle)handle).Parent)}::{md.GetString(md.GetMemberReference((MemberReferenceHandle)handle).Name)}",
            HandleKind.MethodSpecification => Member(md, md.GetMethodSpecification((MethodSpecificationHandle)handle).Method),
            HandleKind.MethodDefinition => $"{TypeName(md, md.GetMethodDefinition((MethodDefinitionHandle)handle).GetDeclaringType())}::{md.GetString(md.GetMethodDefinition((MethodDefinitionHandle)handle).Name)}",
            _ => handle.Kind.ToString(),
        };

        private static string Parent(MetadataReader md, EntityHandle parent) => parent.Kind switch
        {
            HandleKind.TypeReference => TypeName(md, (TypeReferenceHandle)parent),
            HandleKind.TypeDefinition => TypeName(md, (TypeDefinitionHandle)parent),
            HandleKind.TypeSpecification => "(generic instance)",
            _ => parent.Kind.ToString(),
        };

        private static string TypeName(MetadataReader md, TypeReferenceHandle handle)
        {
            var type = md.GetTypeReference(handle);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? $"{TypeName(md, (TypeReferenceHandle)type.ResolutionScope)}+{md.GetString(type.Name)}"
                : $"{md.GetString(type.Namespace)}.{md.GetString(type.Name)}";
        }

        private static string TypeName(MetadataReader md, TypeDefinitionHandle handle)
        {
            var type = md.GetTypeDefinition(handle);
            var declaring = type.GetDeclaringType();
            return declaring.IsNil ? $"{md.GetString(type.Namespace)}.{md.GetString(type.Name)}" : $"{TypeName(md, declaring)}+{md.GetString(type.Name)}";
        }

        private static string Outermost(MetadataReader md, TypeDefinitionHandle handle)
        {
            while (md.GetTypeDefinition(handle).GetDeclaringType() is { IsNil: false } declaring)
            {
                handle = declaring;
            }

            return TypeName(md, handle);
        }

        private static int Parameters(MetadataReader md, BlobHandle signature)
        {
            var blob = md.GetBlobReader(signature);
            var header = blob.ReadSignatureHeader();
            if (header.Kind != SignatureKind.Method)
            {
                return -1;
            }

            if (header.IsGeneric)
            {
                blob.ReadCompressedInteger();
            }

            return blob.ReadCompressedInteger();
        }
    }

    [Fact]
    public void The_check_program_has_no_way_to_call_a_device_method_connect_write_the_registry_or_register_anything()
    {
        var scan = Scan.Of(CheckAssembly());

        // No vendor or device method: only the generic STA object's create, set, get and release are used.
        Assert.DoesNotContain(scan.MemberReferences, r => r.Type == Dispatch + "StaComObject" && r.Member == "Call");
        Assert.Contains(scan.MemberReferences, r => r.Type == Dispatch + "StaComObject" && r.Member == "Set");
        foreach (var type in new[]
        {
            Dispatch + "ActUtlTypeControl", Dispatch + "StaMxComponentSession", Dispatch + "ComMxComponentSessionFactory",
            Dispatch + "IMxComponentSession", Dispatch + "IMxComponentControl", Dispatch + "IMxComponentSessionFactory",
            Dispatch + "MxComponentRejectDriver", Dispatch + "RejectDispatcher", Dispatch + "FakePlc", Dispatch + "SimulatedMxComponentFactory",
            "SmartTrack.ClientCore.Configuration.PlcOptions", "SmartTrack.ClientCore.Configuration.CameraOptions",
            "SmartTrack.ClientCore.Scanning.SickCameraTcpAdapter", "SmartTrack.ClientCore.Production.CameraFeed",
            "System.Net.Sockets.Socket", "System.Net.Sockets.TcpClient", "System.Net.Http.HttpClient",
            "System.Diagnostics.Process", "System.Diagnostics.ProcessStartInfo", "System.Activator",
        })
        {
            Assert.DoesNotContain(type, scan.TypeReferences);
        }

        foreach (var (type, member) in new[]
        {
            ("System.Type", "InvokeMember"), ("System.Type", "GetTypeFromProgID"), ("System.Type", "GetTypeFromCLSID"),
            ("System.Runtime.InteropServices.ComTypes.ITypeInfo", "Invoke"), ("System.Runtime.InteropServices.ComTypes.ITypeInfo", "CreateInstance"),
            ("System.Runtime.InteropServices.ComTypes.ITypeInfo", "AddressOfMember"),
            ("Microsoft.Win32.RegistryKey", "SetValue"), ("Microsoft.Win32.RegistryKey", "CreateSubKey"), ("Microsoft.Win32.RegistryKey", "DeleteSubKey"),
            ("Microsoft.Win32.RegistryKey", "DeleteSubKeyTree"), ("Microsoft.Win32.RegistryKey", "DeleteValue"), ("Microsoft.Win32.Registry", "SetValue"),
        })
        {
            Assert.DoesNotContain(scan.MemberReferences, r => r.Type == type && r.Member == member);
        }

        // Registry keys are opened read-only: only OpenSubKey(name), never the (name, writable) overloads.
        Assert.All(scan.MemberReferences.Where(r => r.Member == "OpenSubKey"), r => Assert.Equal(1, r.Parameters));

        // One import: load a type library without registering it.
        Assert.Equal([("oleaut32.dll", "LoadTypeLibEx")], scan.Imports);

        foreach (var assembly in new[] { "System.Net.Sockets", "System.Net.Http", "System.Net.Primitives", "System.Diagnostics.Process", "SmartTrack.Client" })
        {
            Assert.DoesNotContain(assembly, scan.AssemblyReferences);
        }

        Assert.DoesNotContain(scan.AssemblyReferences, a => a.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_logical_station_property_is_ever_set_or_read_and_only_by_the_sta_wrapper()
    {
        var scan = Scan.Of(CheckAssembly());
        var wrapper = "SmartTrack.MxSdkCheck.ComB1Target";

        var objectUses = scan.Uses.Where(u => u.Target.StartsWith(Dispatch + "StaComObject::", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            ["Create", "Dispose", "Get", "Set"],
            objectUses.Select(u => u.Target[(Dispatch + "StaComObject::").Length..]).Distinct().Order());
        Assert.All(objectUses, u => Assert.Equal(wrapper, u.ContainingType));

        // The wrapper's only literals: the property name and its thread's name. No member name reaches it from outside.
        Assert.Equal(["ActLogicalStationNumber", "MX B1 check STA"], scan.Uses.Where(u => u.ContainingType == wrapper && u.Opcode == "ldstr").Select(u => u.Target).Distinct().Order());
        Assert.DoesNotContain(scan.Uses, u => u.ContainingType == wrapper && u.Opcode == "ldstr" && u.Target != "ActLogicalStationNumber" && u.Target != "MX B1 check STA");

        // The device method names occur only in the signature table that is compared, never called.
        var deviceNames = new[] { "Open", "SetDevice", "GetDevice", "Close" };
        Assert.All(
            scan.Uses.Where(u => u.Opcode == "ldstr" && deviceNames.Contains(u.Target)),
            u => Assert.Equal("SmartTrack.MxSdkCheck.B1Check", u.ContainingType));
    }

    [Fact]
    public void The_type_library_reader_describes_a_real_windows_type_library_without_registering_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // stdole2.tlb, present on every Windows: coclass StdFont.
        var library = TypeLibReader.Describe(
            Path.Combine(Environment.SystemDirectory, "stdole2.tlb"), Guid.Parse("0BE35203-8F91-11CE-9DE3-00AA004BB851"));

        Assert.Equal("stdole", library.LibraryName);
        Assert.Equal("{00020430-0000-0000-C000-000000000046}", library.LibraryGuid);
        Assert.Equal("StdFont", library.ClassName);
        var font = library.Interfaces.Single(i => i.Name == "Font");
        Assert.True(font.Default);
        Assert.False(font.Source);
        Assert.Contains(font.Members, m => m is { Name: "Name", Kind: "var", Signature: "get/put BSTR" });
        Assert.True(library.Interfaces.Single(i => i.Name == "FontEvents").Source);
        var ifont = library.Interfaces.Single(i => i.Name == "IFont");
        Assert.Contains(ifont.Members, m => m is { Name: "Size", Kind: "get", Signature: "() -> CY", Declared: "(out retval PTR(CY)) -> HRESULT" });
        Assert.Contains(ifont.Members, m => m is { Name: "Size", Kind: "put", Signature: "(CY) -> void" });
        Assert.Contains(ifont.Members, m => m is { Name: "SetRatio", Kind: "method", Signature: "(I4, I4) -> void" });
        Assert.Contains(ifont.Members, m => m is { Name: "Clone", Signature: "(out PTR(IFont)) -> void" });
        Assert.Contains(library.Interfaces.Single(i => i.Name == "FontEvents").Members, m => m is { Name: "FontChanged", Signature: "(BSTR) -> void" });
    }

    [Fact]
    public async Task Run_as_a_process_without_an_x86_registration_it_reports_not_executed_and_saves_its_log()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var output = Path.Combine(Path.GetTempPath(), "smarttrack-b1-check-test-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo(DotNet(), [CheckAssembly(), "--out", output])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var text = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));

        // This test host runs 64-bit and this PC has no MX Component: either way B1 is not executed here.
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("B1 NOT EXECUTED / B1 未执行", text, StringComparison.Ordinal);
        Assert.Contains("[NotRun  ] 4 create on STA", text, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(output, "mx-b1-check-*.txt"));
        Assert.Single(Directory.GetFiles(output, "mx-b1-check-*.json"));
        Directory.Delete(output, recursive: true);
    }

    private static string DotNet()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var local = Path.Combine(directory.FullName, ".dotnet", "dotnet.exe");
            if (File.Exists(local))
            {
                return local;
            }
        }

        return "dotnet";
    }
}

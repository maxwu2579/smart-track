using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace SmartTrack.MxSdkCheck;

/// <summary>One member as the type library declares it.</summary>
/// <param name="Kind">method, get, put, putref or var.</param>
/// <param name="Signature">Normalised: <c>(BSTR, I4) -> I4</c>; a <c>[out, retval]</c> parameter is shown as the result
/// and an HRESULT return without one as <c>void</c>, so the dispatch and vtable views of a dual interface compare alike.</param>
/// <param name="Declared">As declared, with flags (<c>in BSTR, in I4, out retval PTR(I4) -> HRESULT</c>).</param>
internal sealed record TypeLibMember(string Name, string Kind, int MemberId, string Signature, string Declared);

internal sealed record TypeLibInterface(string Name, string Guid, string TypeKind, bool Dual, bool Default, bool Source, IReadOnlyList<TypeLibMember> Members);

/// <summary>A coclass and the interfaces it implements, read from its type library.</summary>
internal sealed record TypeLibDescription(
    string Path, string LibraryName, string LibraryGuid, string LibraryVersion, string? ClassName, bool ClassIsControl, IReadOnlyList<TypeLibInterface> Interfaces);

/// <summary>
/// Reads a type library file without registering it (<c>LoadTypeLibEx</c> with <c>REGKIND_NONE</c>) and describes
/// one coclass. Only type information is read (<c>ITypeInfo</c> descriptions); nothing is invoked, created or registered.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class TypeLibReader
{
    private const int RegKindNone = 2;   // REGKIND_NONE: load only, never register
    private const short VtPtr = 26, VtSafeArray = 27, VtCArray = 28, VtUserDefined = 29, VtHResult = 25, VtVoid = 24;

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern ITypeLib LoadTypeLibEx(string file, int regKind);

    public static TypeLibDescription Describe(string path, Guid clsid)
    {
        var library = LoadTypeLibEx(Environment.ExpandEnvironmentVariables(path), RegKindNone);
        try
        {
            library.GetDocumentation(-1, out var libraryName, out _, out _, out _);
            library.GetLibAttr(out var libAttrPointer);
            TYPELIBATTR libAttr;
            try
            {
                libAttr = Marshal.PtrToStructure<TYPELIBATTR>(libAttrPointer);
            }
            finally
            {
                library.ReleaseTLibAttr(libAttrPointer);
            }

            string? className = null;
            var isControl = false;
            var interfaces = new List<TypeLibInterface>();
            try
            {
                library.GetTypeInfoOfGuid(ref clsid, out var coclass);
                coclass.GetDocumentation(-1, out className, out _, out _, out _);
                var classAttr = Attr(coclass);
                isControl = classAttr.wTypeFlags.HasFlag(TYPEFLAGS.TYPEFLAG_FCONTROL);
                for (var i = 0; i < classAttr.cImplTypes; i++)
                {
                    coclass.GetImplTypeFlags(i, out var flags);
                    coclass.GetRefTypeOfImplType(i, out var href);
                    coclass.GetRefTypeInfo(href, out var implemented);
                    var isDefault = flags.HasFlag(IMPLTYPEFLAGS.IMPLTYPEFLAG_FDEFAULT);
                    var isSource = flags.HasFlag(IMPLTYPEFLAGS.IMPLTYPEFLAG_FSOURCE);
                    interfaces.Add(Interface(implemented, isDefault, isSource));

                    // A dual interface: its vtable view as well (the dispatch view is what late binding uses).
                    if (Attr(implemented) is { typekind: TYPEKIND.TKIND_DISPATCH } a && a.wTypeFlags.HasFlag(TYPEFLAGS.TYPEFLAG_FDUAL))
                    {
                        try
                        {
                            implemented.GetRefTypeOfImplType(-1, out var vtableRef);
                            implemented.GetRefTypeInfo(vtableRef, out var vtable);
                            interfaces.Add(Interface(vtable, isDefault, isSource));
                        }
                        catch (COMException)
                        {
                            // No separate vtable view: the dispatch view is listed.
                        }
                    }
                }
            }
            catch (COMException) when (className is null)
            {
                // The coclass is not in this library: report the library only.
            }

            return new(path, libraryName, libAttr.guid.ToString("B").ToUpperInvariant(),
                $"{libAttr.wMajorVerNum}.{libAttr.wMinorVerNum}", className, isControl, interfaces);
        }
        finally
        {
            Marshal.ReleaseComObject(library);
        }
    }

    private static TYPEATTR Attr(ITypeInfo info)
    {
        info.GetTypeAttr(out var pointer);
        try
        {
            return Marshal.PtrToStructure<TYPEATTR>(pointer);
        }
        finally
        {
            info.ReleaseTypeAttr(pointer);
        }
    }

    private static TypeLibInterface Interface(ITypeInfo info, bool isDefault, bool isSource)
    {
        info.GetDocumentation(-1, out var name, out _, out _, out _);
        var attr = Attr(info);
        var members = new List<TypeLibMember>();
        for (var i = 0; i < attr.cFuncs; i++)
        {
            info.GetFuncDesc(i, out var pointer);
            try
            {
                members.Add(Function(info, Marshal.PtrToStructure<FUNCDESC>(pointer)));
            }
            finally
            {
                info.ReleaseFuncDesc(pointer);
            }
        }

        for (var i = 0; i < attr.cVars; i++)
        {
            info.GetVarDesc(i, out var pointer);
            try
            {
                var variable = Marshal.PtrToStructure<VARDESC>(pointer);
                var type = TypeName(info, variable.elemdescVar.tdesc);
                var readOnly = ((VARFLAGS)variable.wVarFlags).HasFlag(VARFLAGS.VARFLAG_FREADONLY);
                members.Add(new(Name(info, variable.memid), "var", variable.memid,
                    readOnly ? $"get {type}" : $"get/put {type}", type + (readOnly ? " readonly" : string.Empty)));
            }
            finally
            {
                info.ReleaseVarDesc(pointer);
            }
        }

        return new(name, attr.guid.ToString("B").ToUpperInvariant(), attr.typekind.ToString().Replace("TKIND_", string.Empty, StringComparison.Ordinal),
            attr.wTypeFlags.HasFlag(TYPEFLAGS.TYPEFLAG_FDUAL), isDefault, isSource, members);
    }

    private static TypeLibMember Function(ITypeInfo info, FUNCDESC function)
    {
        var declared = new List<string>();
        var shown = new List<string>();
        string? retval = null;
        var size = Marshal.SizeOf<ELEMDESC>();
        for (var p = 0; p < function.cParams; p++)
        {
            var element = Marshal.PtrToStructure<ELEMDESC>(function.lprgelemdescParam + (p * size));
            var flags = element.desc.paramdesc.wParamFlags;
            var type = TypeName(info, element.tdesc);
            var marks = string.Join(' ', new[]
            {
                flags.HasFlag(PARAMFLAG.PARAMFLAG_FIN) ? "in" : null,
                flags.HasFlag(PARAMFLAG.PARAMFLAG_FOUT) ? "out" : null,
                flags.HasFlag(PARAMFLAG.PARAMFLAG_FRETVAL) ? "retval" : null,
                flags.HasFlag(PARAMFLAG.PARAMFLAG_FOPT) ? "optional" : null,
            }.Where(m => m is not null));
            declared.Add(marks.Length > 0 ? $"{marks} {type}" : type);

            var pointee = Pointee(type);
            if (flags.HasFlag(PARAMFLAG.PARAMFLAG_FRETVAL))
            {
                retval = pointee ?? type;
            }
            else
            {
                shown.Add(flags.HasFlag(PARAMFLAG.PARAMFLAG_FOUT) ? $"out {pointee ?? type}" : type);
            }
        }

        var returnType = TypeName(info, function.elemdescFunc.tdesc);
        var result = retval ?? (function.elemdescFunc.tdesc.vt is VtHResult or VtVoid ? "void" : returnType);
        var kind = function.invkind switch
        {
            INVOKEKIND.INVOKE_PROPERTYGET => "get",
            INVOKEKIND.INVOKE_PROPERTYPUT => "put",
            INVOKEKIND.INVOKE_PROPERTYPUTREF => "putref",
            _ => "method",
        };
        return new(Name(info, function.memid), kind, function.memid,
            $"({string.Join(", ", shown)}) -> {result}", $"({string.Join(", ", declared)}) -> {returnType}");
    }

    private static string Name(ITypeInfo info, int memberId)
    {
        var names = new string[1];
        info.GetNames(memberId, names, 1, out var count);
        return count > 0 ? names[0] : $"#{memberId}";
    }

    private static string? Pointee(string type) =>
        type.StartsWith("PTR(", StringComparison.Ordinal) && type.EndsWith(')') ? type[4..^1] : null;

    private static string TypeName(ITypeInfo info, TYPEDESC type)
    {
        switch (type.vt)
        {
            case VtPtr:
            case VtSafeArray:
                var inner = Marshal.PtrToStructure<TYPEDESC>(type.lpValue);
                return $"{(type.vt == VtPtr ? "PTR" : "SAFEARRAY")}({TypeName(info, inner)})";
            case VtCArray:
                return "CARRAY";
            case VtUserDefined:
                try
                {
                    info.GetRefTypeInfo((int)type.lpValue, out var referenced);
                    referenced.GetDocumentation(-1, out var name, out _, out _, out _);
                    return name;
                }
                catch (COMException)
                {
                    return "USERDEFINED";
                }

            default:
                return ((VarEnum)type.vt).ToString().Replace("VT_", string.Empty, StringComparison.Ordinal);
        }
    }
}

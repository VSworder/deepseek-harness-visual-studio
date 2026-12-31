// Compile with CppReferences.cs, SearchReports.cs and the same embedded C++ COM
// interfaces as the VSIX. Synthetic callbacks only. No running IDE is required.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Microsoft.VisualStudio.CppSvc.Internal;
using Microsoft.VisualStudio.VC;
using Json = System.Collections.Generic.Dictionary<string, object>;
using Status = Microsoft.VisualStudio.CppSvc.Internal.VCCallHierarchyItemStatus;

internal static class CppReferencesTests
{
    private const string Solution = @"S:\Sample\Example.sln";
    private const string File = @"S:\Sample\Caller.cpp";
    private static int _checks;

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        _checks++;
    }

    private sealed class Text : IVCString
    {
        internal Text(string value) { Value = value; }
        public string Value { get; }
    }

    private sealed class Location : IVCCallHierarchyItemDetails
    {
        internal Status Resolution = Status.VCCallHierarchyItemStatus_Confirmed;
        internal bool Declaration;
        internal int Line = 1;
        public void GetData(out Status status, out IVCString file, out VCTextSpan span)
        {
            status = Resolution;
            file = new Text(File);
            span = new VCTextSpan { iStartLine = Line, iStartIndex = 5, iEndLine = Line, iEndIndex = 8 };
        }
        public void GetData2(out bool declaration, out VCCallHierarchyReadWriteStatus rw, out VCImageMoniker image)
        {
            declaration = Declaration;
            rw = default;
            image = default;
        }
        public void GetProjectInfo(out Guid id, out IVCString name)
        {
            id = Guid.Empty;
            name = new Text("Caller");
        }
        public uint Id => throw new NotSupportedException();
        public string LineText => throw new NotSupportedException();
        public int DisplayTokensCount => throw new NotSupportedException();
        public void GetDisplayToken(int token, out string text, out IVCString type, out bool highlighted)
            => throw new NotSupportedException();
        public void NavigateTo() => throw new NotSupportedException();
        public void SetStatus(Status status) => throw new NotSupportedException();
    }

    private sealed class Group : IVCCallHierarchyScopeItem
    {
        private readonly Location[] _rows;
        internal Group(params Location[] rows) { _rows = rows; }
        public void GetData(out string name, out string sort, out VCImageMoniker image,
                            out IVCCallHierarchyItemDetails[] rows)
        {
            name = sort = "sample";
            image = default;
            rows = _rows;
        }
    }

    private static CppReferences.Results NewSearch() => new CppReferences.Results(new SearchHit
    {
        project = "Library", file = @"S:\Sample\Lib.h", language = "C++",
        line = 3, column = 10, signature = "Add(int, int)", kind = "Symbol"
    });

    private static Json Finish(CppReferences.Results search)
    {
        search.SearchSucceeded();
        search.Done.Task.GetAwaiter().GetResult();
        return (Json)new JavaScriptSerializer().DeserializeObject(search.Render(Solution, null));
    }

    private static void Run()
    {
        var search = NewSearch();
        var unknown = Marshal.GetIUnknownForObject(search);
        var pointer = IntPtr.Zero;
        try
        {
            var iid = typeof(IVCCallHierarchySearchCallback).GUID;
            Check(Marshal.QueryInterface(unknown, ref iid, out pointer) == 0 && pointer != IntPtr.Zero,
                "COM callback available");
        }
        finally
        {
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            Marshal.Release(unknown);
        }

        search.AddScopeItemResult(new Group(new Location(), new Location(),
            new Location { Line = 2, Declaration = true },
            new Location { Line = 3, Resolution = Status.VCCallHierarchyItemStatus_Disconfirmed },
            new Location { Line = 4, Resolution = Status.VCCallHierarchyItemStatus_InComment },
            new Location { Line = 5, Resolution = Status.VCCallHierarchyItemStatus_InString },
            new Location { Line = 6, Resolution = Status.VCCallHierarchyItemStatus_PPif0 }));
        var report = Finish(search);
        var rows = (object[])report["references"];
        Check(rows.Length == 1 && !(bool)report["truncated"], "confirmed non-declarations only, deduplicated");
        var hit = (Json)rows[0];
        Check((string)hit["file"] == File && (string)hit["project"] == "Caller" &&
              (string)hit["language"] == "C++", "originating project and file");
        Check((int)hit["line"] == 2 && (int)hit["column"] == 6, "1-based position");
        Check((string)hit["signature"] == "Add(int, int)" &&
              (string)((Json)report["symbol"])["project"] == "Library", "overload and anchor");
        Check(((object[])report["warnings"]).Length == 0, "no warnings for known exclusions");
        search = NewSearch();
        search.AddScopeItemResult(new Group(new Location { Declaration = true }));
        report = Finish(search);
        Check(((object[])report["references"]).Length == 0 &&
            ((object[])report["warnings"]).Any(w => ((string)w).Contains("reference index")),
            "a native declaration-only result cannot establish that a symbol is unused");
        search = new CppReferences.Results(new SearchHit(), new[]
        {
            new SearchHit { file = File.ToLowerInvariant().Replace('\\', '/'), line = 2, column = 6 }
        });
        search.AddScopeItemResult(new Group(new Location(), new Location { Line = 2 }));
        report = Finish(search);
        Check(((object[])report["references"]).Length == 1 && !search.ConfirmsUsage(File, 2, 6, 3),
            "indexed declaration excluded even if the callback missed its declaration flag");
        Check(search.ConfirmsUsage(File, 3, 8, 3) && !search.ConfirmsUsage(File, 3, 9, 3),
            "match a usage inside the identifier only");
        search = NewSearch();
        search.AddScopeItemResult(new Group(new Location { Resolution = Status.VCCallHierarchyItemStatus_Failed },
            new Location { Resolution = Status.VCCallHierarchyItemStatus_None }));
        report = Finish(search);
        Check(((object[])report["references"]).Length == 0 && ((object[])report["warnings"]).Length > 0,
            "unknown resolution is reported, not assumed correct");
        search = NewSearch();
        search.AddScopeItemResult(new Group(Enumerable.Range(1, 201).Select(i => new Location { Line = i }).ToArray()));
        report = Finish(search);
        Check(((object[])report["references"]).Length == 200 && (bool)report["truncated"], "result limit");
        var pages = new SearchPages();
        var args = new System.Collections.Generic.Dictionary<string, string>
            { ["file"] = File, ["line"] = "1", ["column"] = "4" };
        var query = SearchQuery.Parse(true, args, pages: pages);
        search = new CppReferences.Results(new SearchHit { file = File }, limit: query.CollectionLimit);
        search.AddScopeItemResult(new Group(Enumerable.Range(1, 207).Select(i => new Location { Line = i }).ToArray()));
        search.SearchSucceeded();
        Check(search.ConfirmsUsage(File, 208, 6, 3), "usage confirmation beyond the first page");
        report = (Json)new JavaScriptSerializer().DeserializeObject(search.Render(Solution, null, query));
        Check(((object[])report["references"]).Length == 200 && !(bool)report["incomplete"], "first native page");
        args["cursor"] = (string)report["nextCursor"];
        var next = pages.Next(SearchQuery.Parse(true, args, pages: pages));
        report = (Json)new JavaScriptSerializer().DeserializeObject(next);
        Check(((object[])report["references"]).Length == 7 && !(bool)report["truncated"], "remaining native references");
        foreach (var cap in new[] { SearchReports.Limit, SearchPages.MaxRows })
        {
            var candidate = new CppReferences.Results(new SearchHit { file = File }, limit: cap);
            candidate.AddScopeItemResult(new Group(Enumerable.Range(1, cap + 1)
                .Select(i => new Location { Line = i }).ToArray()));
            candidate.SearchSucceeded();
            Check(candidate.ConfirmsUsage(File, cap + 1, 6, 3), "last retained usage at cap " + cap);
            var other = NewSearch();
            other.AddScopeItemResult(new Group(new Location { Line = cap + 1 }));
            other.SearchSucceeded();
            Check(other.ConfirmsUsage(File, cap + 2, 6, 3), "another overload confirms the same usage");
            bool uncertain = false;
            try { candidate.ConfirmsUsage(File, cap + 2, 6, 3); }
            catch (InvalidOperationException ex) { uncertain = ex.Message.Contains("find_symbols"); }
            Check(uncertain, "a truncated miss cannot establish a unique overload at cap " + cap);
        }
        search = NewSearch();
        search.AddScopeItemResult(new Group(Enumerable.Repeat(new Location(), 201)
            .Concat(new[] { new Location { Line = 2 } }).ToArray()));
        report = Finish(search);
        Check(((object[])report["references"]).Length == 2 && !(bool)report["truncated"], "deduplicate before limit");
        search = NewSearch();
        search.SearchFailed("index unavailable");
        search.SearchSucceeded();
        Check(search.Done.Task.IsFaulted && search.Done.Task.Exception.GetBaseException().Message == "index unavailable",
            "preserve failure reason");
        search = NewSearch();
        search.InvalidateResults();
        Check(search.Done.Task.IsFaulted, "invalidated search");
    }

    private static int Main()
    {
        try
        {
            Run();
            Console.WriteLine(_checks + " C++ reference checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}

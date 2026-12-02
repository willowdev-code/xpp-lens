namespace XppLens.Tests;

/// <summary>End to end: XML fixtures → index → the answers the MCP tools return.</summary>
[Collection("index")]
public class QueryTests(IndexFixture fx)
{
    Queries Q => fx.Q;

    [Fact]
    public void Catalog_puts_publishers_in_tiers()
    {
        var status = fx.Service.StatusText();
        Assert.StartsWith($"xpp-lens {Updater.Current}", status);
        Assert.Contains("| full (custom code) | 1 |", status);
        Assert.Contains("| standard (Microsoft) | 1 |", status);
        Assert.Contains("full-tier models (1): ContosoCore", status);
    }

    [Fact]
    public void Status_skips_slow_counts_unless_asked()
    {
        var quick = fx.Service.StatusText();
        Assert.Contains("| objects | methods | members | sources | refs | labels |", quick);
        Assert.Contains("not counted", quick);
        var full = fx.Service.StatusText(counts: true);
        Assert.Contains("| objects | methods | members | sources | refs | labels |", full);
        Assert.DoesNotContain("not counted", full);
    }

    [Fact]
    public void Status_draws_console_tables()
    {
        var box = fx.Service.StatusText(style: TableStyle.Box);
        Assert.Contains("┌", box);
        Assert.Contains("│ full (custom code)", box);
        var ascii = fx.Service.StatusText(style: TableStyle.Ascii);
        Assert.Contains("| full (custom code)", ascii);
        Assert.DoesNotContain("│", ascii);
    }

    [Fact]
    public void Find_treats_underscore_literally()
    {
        var res = Q.Find("calc_T*", "method", null, null, 40);
        Assert.Contains("ContosoHelper.calc_Total", res);
        Assert.DoesNotContain("calcXTotal", res);
    }

    [Fact]
    public void Find_extension_by_dotted_name()
    {
        var res = Q.Find("*Customer.Contoso", null, "tableext", null, 40);
        Assert.Contains("AxTableExtension DemoCustomer.Contoso", res);
    }

    [Fact]
    public void Find_batch_returns_a_section_per_query()
    {
        var res = Q.Find("DemoCustomer; ContosoHelper.customer", null, null, null, 5);
        Assert.Contains("### DemoCustomer", res);
        Assert.Contains("### ContosoHelper.customer", res);
        Assert.Contains("AxClass ContosoHelper.customer", res);
    }

    [Fact]
    public void Object_skeleton_and_batch()
    {
        var res = Q.Object("DemoCustomer; DemoInvoice", "table", null);
        Assert.Contains("### DemoCustomer", res);
        Assert.Contains("AccountNum: String edt=DemoAccount mandatory", res);
        Assert.Contains("AccountIdx: (AccountNum) unique AK", res);
        Assert.Contains("DemoCustomer: DemoCustomer card=ZeroMore relCard=ExactlyOne on InvoiceAccount=AccountNum", res);
        Assert.Contains("DemoCustomer_Contoso_Extension", res);
    }

    [Fact]
    public void Method_full_fragment_and_batch()
    {
        var full = Q.Method("ContosoInvoiceService", "run", null);
        Assert.Contains("ContosoInvoiceService.xml:", full);
        Assert.Contains("ttsbegin;", full);
        Assert.DoesNotContain("fragment:", full);

        var frag = Q.Method("ContosoInvoiceService", "run", null, match: "\\.update\\(", context: 0);
        Assert.Contains("fragment: 1 line(s) matching", frag);
        Assert.Contains("customer.update();", frag);
        Assert.Contains("DemoCustomer customer = DemoCustomer::find('C0001');", frag);
        Assert.DoesNotContain("info(strFmt", frag);

        var batch = Q.Method("ContosoHelper.calc_Total; DemoCustomer::find", null, null);
        Assert.Contains("### ContosoHelper.calc_Total", batch);
        Assert.Contains("### DemoCustomer.find", batch);
        Assert.Contains("select firstonly customer", batch);
    }

    [Fact]
    public void Callers_cover_typed_chained_extension_and_standard_code()
    {
        var res = Q.Callers("DemoCustomer", "creditMax", 1, 80);
        Assert.Contains("ContosoInvoiceService.run", res);
        Assert.Contains("ContosoHelper.calc_Total", res);
        Assert.Contains("DemoCustomer_Contoso_Extension.validateWrite", res);
        Assert.Contains("(chained)", res);
        Assert.Contains("DemoPosting.post [StdBase, std]", res);
        Assert.Contains("in standard code", res);

        var noStd = Q.Callers("DemoCustomer", "creditMax", 1, 80, standard: false);
        Assert.DoesNotContain("DemoPosting.post", noStd);
    }

    [Fact]
    public void Callers_of_an_extension_class_method_include_calls_on_the_extended_object()
    {
        // this.contosoCheckReady() inside the CoC class is recorded as DemoCustomer.contosoCheckReady.
        var res = Q.Callers("DemoCustomer_Contoso_Extension", "contosoCheckReady", 1, 80);
        Assert.Contains("calls on DemoCustomer, which this class extends): 1 reference(s)", res);
        Assert.Contains("DemoCustomer_Contoso_Extension.validateWrite", res);
    }

    [Fact]
    public void Chained_call_inside_standard_code_is_found()
    {
        var res = Q.Callers("DemoCustomer", "name", 1, 80);
        Assert.Contains("DemoPosting.post [StdBase, std]", res);
        Assert.Contains("ContosoInvoiceService.run", res);
    }

    [Fact]
    public void Refs_include_members_on_chained_receivers()
    {
        var res = Q.Refs("DemoCustomer", "creditMax", null, null, 150);
        Assert.Contains("on chained receivers", res);
        Assert.Contains("DemoCustomer.find().creditMax", res);
    }

    [Fact]
    public void Refs_take_table_dot_field_like_find()
    {
        // The same answer for name="Table.member" as for name + member; an extension named "Base.Model" stays an object.
        var split = Q.Refs("DemoCustomer.creditMax", null, null, null, 150);
        Assert.Contains("DemoCustomer.find().creditMax", split);
        Assert.Contains("(read as name=DemoCustomer member=creditMax)", split);
        Assert.Contains("(read as name=DemoCustomer member=creditMax)", Q.Refs("DemoCustomer::creditMax", null, null, null, 150));
        Assert.DoesNotContain("read as", Q.Refs("DemoCustomer.Contoso", null, null, null, 150));
    }

    [Fact]
    public void Model_filters_take_lists()
    {
        Assert.True(Store.ModelMatches("Nope;Contoso*", "ContosoCore", "ContosoCore"));
        Assert.True(Store.ModelMatches("stdbase", "StdBase", "StdBase"));
        Assert.False(Store.ModelMatches("Nope;Other*", "ContosoCore", "ContosoCore"));
        Assert.True(Store.ModelMatches(null, "x", "y"));

        var both = Q.Find("Demo*", "object", null, "Nope;StdBase", 40);
        Assert.Contains("DemoCustomer", both);
        var refs = Q.Refs("DemoCustomer", null, null, "Nope;Contoso*", 150);
        Assert.Contains("ContosoCore", refs);
        Assert.DoesNotContain("[StdBase", refs);
    }

    [Fact]
    public void Find_takes_extension_dot_field()
    {
        // The table extension "DemoCustomer.Contoso" adds ContosoSegment_Code.
        var res = Q.Find("DemoCustomer.Contoso.ContosoSegment_Code", null, null, null, 40);
        Assert.Contains("DemoCustomer.Contoso.ContosoSegment_Code (field)", res);
    }

    [Fact]
    public void Method_with_only_lines_shows_the_file()
    {
        var res = Q.Method("ContosoHelper", "null", null, null, "1-12", 3);
        Assert.Contains("ContosoHelper.xml:1-12", res);
        Assert.Contains("     1: <?xml", res);
        Assert.Contains("lines 'x'", Q.Method("ContosoHelper", null, null, null, "x", 3));
    }

    [Fact]
    public void Table_properties_show_their_defaults()
    {
        var props = Q.Object("DemoCustomer", "table", "props", null, 0, null);
        Assert.Contains("SaveDataPerCompany=Yes (default)", props);
        Assert.Contains("TableType=RegularTable (default)", props);
        Assert.Contains("SaveDataPerCompany=Yes", Q.Find("Demo*", null, "table", null, 40, "SaveDataPerCompany"));
    }

    [Fact]
    public void Callees_show_resolved_chains()
    {
        var res = Q.Callees("ContosoInvoiceService", "run", null);
        Assert.Contains("DemoCustomer::find", res);
        Assert.Contains("DemoCustomer.find().name (= DemoCustomer.name)", res);
        Assert.Contains("@DemoLabels:CreditLimit", res);
    }

    [Fact]
    public void Extensions_list_coc_table_extension_and_handlers()
    {
        var res = Q.Extensions("DemoCustomer");
        Assert.Contains("DemoCustomer_Contoso_Extension", res);
        Assert.Contains("wraps validateWrite", res);
        Assert.Contains("AxTableExtension DemoCustomer.Contoso", res);
        Assert.Contains("ContosoSegment_Code", res);
        Assert.Contains("ContosoEventHandlers.DemoCustomer_onInserted", res);
    }

    [Fact]
    public void Scaffold_coc_wrapper_has_exact_signature_without_defaults()
    {
        var res = Q.Scaffold("coc", "DemoCustomer", "find", null, null, "table");
        Assert.Contains("[ExtensionOf(tableStr(DemoCustomer))]", res);
        Assert.Contains("final class DemoCustomer_Contoso_Extension", res);
        Assert.Contains("public static DemoCustomer find(DemoAccount _account, boolean _forUpdate)", res);
        Assert.Contains("DemoCustomer ret = next find(_account, _forUpdate);", res);
        Assert.Contains("existing extension classes of DemoCustomer", res);
    }

    [Fact]
    public void Scaffold_coc_on_form_data_source()
    {
        var res = Q.Scaffold("coc", "DemoCustomer", "validateWrite", "DemoCustomer", null);
        Assert.Contains("[ExtensionOf(formDataSourceStr(DemoCustomer, DemoCustomer))]", res);
        Assert.Contains("boolean ret = next validateWrite();", res);
    }

    [Fact]
    public void Scaffold_event_learns_parameters_and_rejects_unknown_events()
    {
        var res = Q.Scaffold("event", "DemoCustomer", "onValidatedWrite", null, null, "table");
        Assert.Contains("[DataEventHandler(tableStr(DemoCustomer), DataEventType::ValidatedWrite)]", res);
        Assert.Contains("public static void DemoCustomer_onValidatedWrite(Common sender, DataEventArgs e)", res);

        var bad = Q.Scaffold("event", "DemoCustomer", "Exploded", null, null, "table");
        Assert.Contains("Known:", bad);
        Assert.Contains("Inserted", bad);
    }

    [Fact]
    public void Scaffold_delegate_subscriber()
    {
        var res = Q.Scaffold("delegate", "DemoPosting", "posted", null, null);
        Assert.Contains("[SubscribesTo(classStr(DemoPosting), delegateStr(DemoPosting, posted))]", res);
        Assert.Contains("public static void DemoPosting_posted(DemoCustomer _customer)", res);
    }

    [Fact]
    public void Security_chain_from_menu_item_to_roles()
    {
        var res = Q.Security("DemoCustomer", "display", 40);
        Assert.Contains("privilege DemoCustomerMaintain", res);
        Assert.Contains("grant=Delete,Read,Update", res);
        Assert.Contains("duty DemoCustomerDuty", res);
        Assert.Contains("roles: DemoClerk", res);

        var role = Q.Security("DemoClerk", "role", 40);
        Assert.Contains("DemoCustomerDuty: 1 privilege(s)", role);

        var form = Q.Security("DemoCustomer", "form", 40);
        Assert.Contains("is opened by 1 menu item(s)", form);
    }

    [Fact]
    public void Join_path_over_two_relations()
    {
        var res = Q.Join("DemoInvoiceLine", "DemoCustomer", 3, 3);
        Assert.Contains("DemoInvoiceLine → DemoCustomer: 2 hop(s)", res);
        Assert.Contains("where demoInvoice.InvoiceId == demoInvoiceLine.InvoiceId", res);
        Assert.Contains("where demoCustomer.AccountNum == demoInvoice.InvoiceAccount", res);

        var back = Q.Join("DemoCustomer", "DemoInvoice", 3, 3);
        Assert.Contains("reverse", back);
        Assert.Contains("where demoInvoice.InvoiceAccount == demoCustomer.AccountNum", back);
    }

    [Fact]
    public void Entity_by_name_public_name_and_table()
    {
        var res = Q.Entity("DemoCustomerEntity", null, 200);
        Assert.Contains("PublicEntityName=DemoCustomer", res);
        Assert.Contains("CustomerAccount ← DemoCustomer.AccountNum", res);
        Assert.Contains("DemoInvoice: DemoInvoice joinMode=OuterJoin on InvoiceAccount=DemoCustomer.AccountNum", res);
        Assert.Contains("EntityKey (CustomerAccount)", res);
        Assert.Contains("staging table: DemoCustomerStaging", res);

        Assert.Contains("AxDataEntityView DemoCustomerEntity", Q.Entity("DemoCustomers", null, 200));
        Assert.Contains("DemoCustomerEntity [StdBase, std] — data source DemoInvoice", Q.Entity("DemoInvoice", null, 200));
    }

    [Fact]
    public void Changed_lists_recent_files_only()
    {
        var res = Q.Changed("1h", null, null, 100);
        Assert.Contains("AxClass ContosoHelper", res);
        Assert.DoesNotContain("ContosoInvoiceService", res);
        Assert.StartsWith("nothing changed", Q.Changed("2026-01-01", "StdBase", null, 100).Replace("\r", ""));
    }

    [Fact]
    public void Build_errors_map_to_file_lines()
    {
        var res = Q.BuildErrors(null, null, 50);
        Assert.Contains("ContosoCore — project build", res);
        Assert.Contains(": 1 warning | model build", res);
        Assert.Contains("1 error, 1 warning", res);
        // Compiler line 8: declaration has 2 lines, run starts at file line 14 → its 6th line is file line 19.
        Assert.Contains("Error AxClass ContosoInvoiceService.run → ", res);
        Assert.Contains("ContosoInvoiceService.xml:19:9", res);
        Assert.Contains("[file changed after this build", res);
        Assert.DoesNotContain("BPUnusedMethod", res);
        var warnings = Q.BuildErrors(null, "warning", 50);
        Assert.Contains("BPUnusedMethod", warnings);
        Assert.Contains("Warning AxClass ContosoEventHandlers", warnings);
    }

    [Fact]
    public void Build_errors_list_objects_not_compiled_yet()
    {
        // Project build 2025, ContosoHelper.xml saved minutes ago, the other files in 2024 (between the two builds).
        var res = Q.BuildErrors("ContosoCore", null, 50);
        Assert.Contains("not compiled yet — 1 object(s) changed after the project build", res);
        Assert.Contains("AxClass ContosoHelper", res);
        Assert.Contains("changed between the model build and the project build", res);

        var since = Q.Changed("build", null, null, 100);
        Assert.Contains("ContosoCore — 1 object(s) changed after the project build", since);
        Assert.Contains("AxClass ContosoHelper", since);
        Assert.DoesNotContain("ContosoInvoiceService", since);
    }

    [Fact]
    public void Form_data_sources_show_properties_and_fields_on_request()
    {
        var all = Q.Object("DemoCustomer", "form", "datasources", null, 0, null);
        Assert.Contains("DemoCustomer: DemoCustomer insertIfEmpty=No allowDelete=No fields(2)", all);
        Assert.Contains("parent=<data source name>", all);
        Assert.DoesNotContain("AccountNum", all);

        var one = Q.Object("DemoCustomer", "form", null, "DemoCustomer", 0, null);
        Assert.Contains("data source DemoCustomer: DemoCustomer", one);
        Assert.Contains("fields (2): AccountNum, CreditLimit", one);
        Assert.DoesNotContain("no element named", one);

        Assert.Contains("no data source named 'Nope' (DemoCustomer)", Q.Object("DemoCustomer", "form", "datasources", "Nope", 0, null));
    }

    [Fact]
    public void Find_by_base_object_includes_its_extensions()
    {
        // ContosoSegment_Code is added to DemoCustomer by the table extension DemoCustomer.Contoso.
        var res = Q.Find("DemoCustomer.ContosoSegment_Code", null, null, null, 40);
        Assert.Contains("AxTableExtension DemoCustomer.Contoso.ContosoSegment_Code (field)", res);
        Assert.Contains("DemoCustomer.Contoso.ContosoSegment_Code", Q.Find("DemoCustomer.Contoso*", "field", null, null, 40));
        Assert.Contains("ContosoSegment_Code", Q.Find("Demo*.ContosoSeg*", null, null, null, 40));
    }

    [Fact]
    public void Wildcard_find_gives_the_same_answer_from_the_names_in_memory()
    {
        string[] queries = ["*Invoice*", "Contoso", "calc_T*", "Demo?ustomer", "*.validateWrite", "credit"];
        var fromIndex = queries.Select(q => Q.Find(q, null, null, null, 40)).ToList();
        try
        {
            fx.Service.BuildNames();
            Assert.True(fx.Service.Names.Ready);
            Assert.True(fx.Service.Names.Count > 10);
            var fromMemory = queries.Select(q => Q.Find(q, null, null, null, 40)).ToList();
            for (int i = 0; i < queries.Length; i++) Assert.Equal(fromIndex[i], fromMemory[i]);
            Assert.Equal("objects (0):", Q.Find("*NoSuchNameAnywhere*", null, null, null, 40));
        }
        finally
        {
            fx.Service.Names.Invalidate();
        }
    }

    [Fact]
    public void Parallel_reads_give_the_same_answers()
    {
        Func<string>[] calls =
        [
            () => Q.Find("*Invoice*", null, null, null, 40),
            () => Q.Object("ContosoHelper", null, null, null, 0, null),
            () => Q.Method("ContosoInvoiceService", "run", null, null, null, 3),
            () => Q.Refs("DemoCustomer", null, null, null, 150),
            () => Q.Callers("DemoPosting", "post", 1, 80),
        ];
        var expected = calls.Select(c => c()).ToList();
        var results = new string[calls.Length * 8];
        Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => results[i] = calls[i % calls.Length]());
        for (int i = 0; i < results.Length; i++) Assert.Equal(expected[i % calls.Length], results[i]);
    }

    [Fact]
    public void Find_lists_a_property_of_every_object_of_a_type()
    {
        var res = Q.Find("*", null, "entity", null, 40, "PublicEntityName;PublicCollectionName");
        Assert.Contains("1 object(s) of type AxDataEntityView", res);
        Assert.Contains("DemoCustomerEntity [StdBase, std]  PublicEntityName=DemoCustomer; PublicCollectionName=DemoCustomers", res);

        Assert.Contains("PublicEntityName=DemoCustomer", Q.Find("*", null, "entity", "StdBase", 40, "PublicEntityName=Demo*"));
        Assert.StartsWith("nothing found", Q.Find("*", null, "entity", null, 40, "PublicEntityName=*Vendor*"));
        Assert.Contains("needs a scope", Q.Find("*", null, null, null, 40, "Label"));
        Assert.Contains("TableGroup=", Q.Find("Demo*", null, "table", null, 40, "TableGroup"));
    }

    [Fact]
    public void Grep_takes_several_object_names()
    {
        var both = Q.Grep(@"\(", null, null, "ContosoHelper;ContosoInvoice*", false, 200);
        Assert.Contains("ContosoHelper", both);
        Assert.Contains("ContosoInvoiceService", both);
        Assert.DoesNotContain("ContosoEventHandlers", both);
        Assert.DoesNotContain("ContosoInvoiceService", Q.Grep(@"\(", null, null, "ContosoHelper", false, 200));
    }

    [Fact]
    public void Standard_grep_without_scope_points_to_refs()
    {
        var res = Q.Grep("DemoCustomer::find", null, null, null, true, 10);
        Assert.Contains("pass model", res);
        Assert.Contains("xpp_callers objectName=DemoCustomer method=find", res);
    }

    [Fact]
    public void Labels_resolve_and_search()
    {
        Assert.Contains("en-US: Credit limit", Q.Label("@DemoLabels:CreditLimit", null, 30));
        Assert.Contains("@DemoLabels:Customer", Q.Label("Customer", null, 30));
    }
}

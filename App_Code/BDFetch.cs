using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;

// ---------------------------------------------------------------------------------------------
// BDFetch - hard coded port of the Gears (Jellis Craig) "FetchBD" import process.
//
// Gears drives its import from the bdTables / bdTableColumns database tables. Here the same
// metadata (BoxDice field -> target column, data type) is hard coded in BDTables below, targeting
// the existing Paymaker bd* import tables, so the same data lands in the same tables as the old
// Blimps import (App_Code/Blimps.cs), but is fetched through the new BoxDice GraphQL client_api
// using cursor paging (cursor / hasMore / deletedIds) instead of the old REST "Range: ts=" paging.
//
// NOTE: this site is compiled by an old CodeDom compiler - keep to C# 5 syntax (no ?. , $"", nameof,
// expression bodied members, out var, etc.).
// ---------------------------------------------------------------------------------------------

public enum BDType {
    ID,
    Int,
    Float,
    String,
    Bool,
    Date,
    DateTime
}

public delegate string BDValueFunc(JObject Item, BDRunContext Ctx);

public delegate bool BDRowFilter(JObject Item);

/// <summary>
/// State shared by all the tables of one import run
/// </summary>
public class BDRunContext {
    public BDFetchClient Client;

    /// <summary>
    /// CommissionDeductionReason id -> name (the deduction REASON column holds the name, not the id)
    /// </summary>
    public Dictionary<int, string> Reasons = new Dictionary<int, string>();

    /// <summary>
    /// Cache of the IDs that exist in a parent table, used to skip rows whose parent isn't there
    /// </summary>
    public Dictionary<string, HashSet<int>> RefSets = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A column mapping: BoxDice field -> Paymaker column
/// </summary>
public class BDCol {
    public string BDField;
    public string Column;
    public BDType Type;

    /// <summary>Only written when the row is inserted</summary>
    public bool InsertOnly;

    /// <summary>Only written when the row is updated (and, for change detected tables, only when something changed)</summary>
    public bool UpdateOnly;

    /// <summary>A null/missing value is written as 0 (the old import wrote 0 for absent ints)</summary>
    public bool ZeroIfNull;

    /// <summary>A zero value is written as NULL</summary>
    public bool NullIfZero;

    /// <summary>The value is only used if it exists in this table, otherwise NULL (replaces the old "does it exist" checks)</summary>
    public string RefTable;

    /// <summary>A fixed SQL literal</summary>
    public string ConstantSQL;

    /// <summary>Computes the SQL literal from the whole item</summary>
    public BDValueFunc Custom;

    /// <summary>The BoxDice fields a Custom column reads</summary>
    public string[] CustomFields;

    public static BDCol Map(string BDField, string Column, BDType Type) {
        BDCol c = new BDCol();
        c.BDField = BDField;
        c.Column = Column;
        c.Type = Type;
        return c;
    }

    public static BDCol Constant(string Column, string SQL, bool InsertOnly, bool UpdateOnly) {
        BDCol c = new BDCol();
        c.Column = Column;
        c.ConstantSQL = SQL;
        c.InsertOnly = InsertOnly;
        c.UpdateOnly = UpdateOnly;
        return c;
    }

    public static BDCol Computed(string Column, BDValueFunc Func, params string[] Fields) {
        BDCol c = new BDCol();
        c.Column = Column;
        c.Custom = Func;
        c.CustomFields = Fields;
        return c;
    }

    public BDCol Ref(string Table) {
        RefTable = Table;
        return this;
    }

    public BDCol Zero() {
        ZeroIfNull = true;
        return this;
    }

    public BDCol NullZero() {
        NullIfZero = true;
        return this;
    }
}

/// <summary>
/// A parent record that must exist for the row to be imported
/// </summary>
public class BDRequiredRef {
    public string Field;
    public string Table;

    public BDRequiredRef(string Field, string Table) {
        this.Field = Field;
        this.Table = Table;
    }
}

/// <summary>
/// One BoxDice entity -> one Paymaker import table
/// </summary>
public class BDTableDef {
    /// <summary>Key used for the stored cursor</summary>
    public string Name;

    /// <summary>The GraphQL root field, e.g. salesListings</summary>
    public string Root;

    /// <summary>The Paymaker table</summary>
    public string Table;

    public List<BDCol> Cols = new List<BDCol>();
    public List<BDRequiredRef> RequiredRefs = new List<BDRequiredRef>();
    public BDRowFilter Filter;

    /// <summary>Extra BoxDice fields the Filter reads</summary>
    public string[] FilterFields;

    /// <summary>
    /// SQL run for deletedIds, {0} is the comma separated list of IDs. Null = the default "DELETE FROM table WHERE ID IN ({0})"
    /// </summary>
    public string DeleteSQL;

    public bool ApplyDeletes = true;

    /// <summary>
    /// Update only when something actually changed (uses EXCEPT so NULLs compare equal)
    /// </summary>
    public bool ChangeDetect;

    /// <summary>Needs the deduction reason lookup loaded first</summary>
    public bool NeedsReasons;

    /// <summary>Run after the table has been imported</summary>
    public Action AfterRun;

    public BDTableDef(string Name, string Root, string Table) {
        this.Name = Name;
        this.Root = Root;
        this.Table = Table;
    }

    public BDTableDef Add(BDCol Col) {
        Cols.Add(Col);
        return this;
    }

    public BDTableDef Require(string Field, string RefTable) {
        RequiredRefs.Add(new BDRequiredRef(Field, RefTable));
        return this;
    }

    /// <summary>
    /// The distinct BoxDice fields to ask for
    /// </summary>
    public string getFieldList() {
        List<string> lFields = new List<string>();
        lFields.Add("id");
        foreach (BDCol c in Cols) {
            if (c.BDField != null)
                addField(lFields, c.BDField);
            if (c.CustomFields != null) {
                foreach (string f in c.CustomFields)
                    addField(lFields, f);
            }
        }
        foreach (BDRequiredRef r in RequiredRefs)
            addField(lFields, r.Field);
        if (FilterFields != null) {
            foreach (string f in FilterFields)
                addField(lFields, f);
        }
        return string.Join(" ", lFields.ToArray());
    }

    private static void addField(List<string> lFields, string Field) {
        if (!lFields.Contains(Field))
            lFields.Add(Field);
    }
}

/// <summary>
/// The hard coded table definitions (Paymaker's equivalent of the Gears bdTables / bdTableColumns rows).
/// BoxDice field names and types come from the Gears bdTableColumns dump.
/// </summary>
public static class BDTables {
    private static List<BDTableDef> lTables = null;

    /// <summary>
    /// All the tables in the order they must be imported (parents before children)
    /// </summary>
    public static List<BDTableDef> getAll() {
        if (lTables != null)
            return lTables;

        List<BDTableDef> l = new List<BDTableDef>();

        // ---- Property type / category
        l.Add(new BDTableDef("PropertyType", "propertyTypes", "bdPROPERTYTYPE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String)));

        l.Add(new BDTableDef("PropertyCategory", "propertyCategories", "bdPROPERTYCATEGORY")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String))
            .Add(BDCol.Map("propertyTypeId", "PROPERTYTYPEID", BDType.ID).Zero()));

        // ---- Listing source
        l.Add(new BDTableDef("Source", "sources", "bdLISTINGSOURCE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String))
            .Add(BDCol.Constant("ISCOMPANY", "0", false, false)));

        // ---- Office (not deleted - offices are referenced by historic data)
        BDTableDef tOffice = new BDTableDef("Office", "offices", "bdOFFICE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String))
            .Add(BDCol.Constant("CODE", "N''", true, false))
            .Add(BDCol.Constant("ISACTIVE", "1", true, false));
        tOffice.ApplyDeletes = false;
        l.Add(tOffice);

        // ---- Consultant (only written when something changed, flags ISMODIFIED when it did; archived -> ISACTIVE = 0)
        BDTableDef tConsultant = new BDTableDef("Consultant", "consultants", "bdCONSULTANT")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("firstName", "FIRSTNAME", BDType.String))
            .Add(BDCol.Map("lastName", "LASTNAME", BDType.String))
            .Add(BDCol.Map("email", "EMAIL", BDType.String))
            .Add(BDCol.Map("mobile", "TELEPHONE", BDType.String))
            .Add(BDCol.Map("initials", "INITIALS", BDType.String))
            .Add(BDCol.Map("officeId", "OFFICEID", BDType.ID).Zero())
            .Add(BDCol.Computed("ISACTIVE", consultantIsActive, "archived"))
            .Add(BDCol.Constant("ISDELETED", "0", true, false))
            .Add(BDCol.Constant("ISMODIFIED", "1", false, true));
        tConsultant.ChangeDetect = true;
        tConsultant.ApplyDeletes = false;
        tConsultant.Filter = consultantHasLastName;
        tConsultant.FilterFields = new string[] { "lastName" };
        l.Add(tConsultant);

        // ---- Property (not deleted - listings reference them)
        BDTableDef tProperty = new BDTableDef("Property", "properties", "bdPROPERTY")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("address", "ADDRESS", BDType.String))
            .Add(BDCol.Map("postcode", "POSTCODE", BDType.String))
            .Add(BDCol.Map("state", "STATE", BDType.String))
            .Add(BDCol.Map("suburb", "SUBURB", BDType.String))
            .Add(BDCol.Map("unit", "UNIT", BDType.String))
            .Add(BDCol.Map("propertyCategoryId", "PROPERTYCATEGORYID", BDType.ID).Zero())
            .Add(BDCol.Map("propertyTypeId", "PROPERTYTYPEID", BDType.ID).Zero())
            .Add(BDCol.Map("landMeasure", "LANDMEASURE", BDType.String))
            .Add(BDCol.Map("landSize", "LANDSIZE", BDType.Float))
            .Add(BDCol.Map("yearBuilt", "YEARBUILT", BDType.String))
            .Add(BDCol.Map("rooms", "ROOMS", BDType.Int))
            .Add(BDCol.Map("beds", "BEDS", BDType.Int))
            .Add(BDCol.Map("landDescription", "LANDDESCRIPTION", BDType.String))
            .Add(BDCol.Map("houseSize", "HOUSESIZE", BDType.Float))
            .Add(BDCol.Map("houseMeasure", "HOUSEMEASURE", BDType.String))
            .Add(BDCol.Map("houseDescription", "DESCRIPTION", BDType.String))
            .Add(BDCol.Constant("ISACTIVE", "1", true, false));
        tProperty.ApplyDeletes = false;
        l.Add(tProperty);

        // ---- Sales listing (skipped if its property hasn't been imported; deletes cascade like the old deleteListingRecords)
        BDTableDef tListing = new BDTableDef("SalesListing", "salesListings", "bdSALESLISTING")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("propertyId", "PROPERTYID", BDType.ID))
            .Add(BDCol.Map("officeId", "OFFICEID", BDType.ID).Zero())
            .Add(BDCol.Map("reportingOfficeId", "REPORTINGOFFICEID", BDType.ID).Zero())
            .Add(BDCol.Map("description", "DESCRIPTION", BDType.String))
            .Add(BDCol.Map("internetHits", "INTERNETHITS", BDType.String))
            .Add(BDCol.Map("displayPrice", "DISPLAYPRICE", BDType.String))
            .Add(BDCol.Map("vendorPrice", "VENDORPRICE", BDType.Float))
            .Add(BDCol.Map("consultant1Id", "CONSULTANT1ID", BDType.ID))
            .Add(BDCol.Map("consultant2Id", "CONSULTANT2ID", BDType.ID))
            .Add(BDCol.Map("consultant3Id", "CONSULTANT3ID", BDType.ID))
            .Add(BDCol.Map("auctioneerId", "AUCTIONEERID", BDType.ID).NullZero())
            .Add(BDCol.Map("dateWithdrawn", "WITHDRAWNON", BDType.Date))
            .Add(BDCol.Map("dateListed", "LISTEDDATE", BDType.Date))
            .Add(BDCol.Map("privateSaleEndTime", "PRIVATESALEENDSAT", BDType.DateTime))
            .Add(BDCol.Map("auctionTime", "AUCTIONAT", BDType.DateTime))
            .Add(BDCol.Map("passedInAuctionTime", "PASSEDINAUCTIONAT", BDType.DateTime))
            .Add(BDCol.Map("status", "STATUS", BDType.String))
            .Add(BDCol.Map("priceUndisclosed", "PRICEUNDISCLOSED", BDType.Bool))
            .Add(BDCol.Map("situationVerySensitive", "SITUATIONVERYSENTITIVE", BDType.Bool))
            .Add(BDCol.Map("passedInAuction", "PASSEDINAUCTION", BDType.Bool))
            .Add(BDCol.Map("listingType", "LISTINGTYPE", BDType.String))
            .Add(BDCol.Map("listingSourceId", "LISTINGSOURCEID", BDType.ID).Ref("bdLISTINGSOURCE"))
            .Require("propertyId", "bdPROPERTY");
        // Only the offices in web.config IncludedBnDOfficeIDs (same list Sale.processBDImports uses). Everything that hangs off a
        // listing (vouchers, commissions, deductions, expenses, contact activity) is then skipped too, see BDFetchProcess.getRefSet.
        tListing.Filter = listingInIncludedOffice;
        tListing.FilterFields = new string[] { "officeId" };
        tListing.DeleteSQL = @"
            DELETE FROM bdSALESLISTINGEXPENSE WHERE SALESLISTINGID IN ({0});
            DELETE FROM bdCOMMISSION WHERE SALESVOUCHERID IN (SELECT ID FROM bdSALESVOUCHER WHERE SALESLISTINGID IN ({0}));
            DELETE FROM bdSALESVOUCHERDEDUCTION WHERE SALESVOUCHERID IN (SELECT ID FROM bdSALESVOUCHER WHERE SALESLISTINGID IN ({0}));
            DELETE FROM bdSALESVOUCHER WHERE SALESLISTINGID IN ({0});
            DELETE FROM bdCONTACTACTIVITY WHERE SALESLISTINGID IN ({0});
            DELETE FROM bdSALESLISTING WHERE ID IN ({0});";
        l.Add(tListing);

        // ---- Sales voucher (gross commission is stored ex GST, as before)
        BDTableDef tVoucher = new BDTableDef("SalesVoucher", "salesVouchers", "bdSALESVOUCHER")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("salesListingId", "SALESLISTINGID", BDType.ID))
            .Add(BDCol.Map("salePrice", "SALEPRICE", BDType.Float))
            .Add(BDCol.Computed("GROSSCOMMISSION", voucherGrossCommission, "grossCommission", "grossCommissionCriteria"))
            .Add(BDCol.Map("saleStatus", "SALESTATUS", BDType.String))
            .Add(BDCol.Map("saleDate", "SOLDDATE", BDType.Date))
            .Add(BDCol.Map("commissionDrawnDate", "COMMISSIONDRAWNDATE", BDType.Date))
            .Add(BDCol.Map("expectedSettlementDate", "EXPECTEDSETTLEMENT", BDType.Date))
            .Add(BDCol.Map("expectedUnconditionalDate", "EXPECTEDUNCONDITIONAL", BDType.Date))
            .Add(BDCol.Map("actualSettlementDate", "ACTUALSETTLEMENT", BDType.Date))
            .Add(BDCol.Map("actualUnconditionalDate", "ACTUALUNCONDITIONAL", BDType.Date))
            .Require("salesListingId", "bdSALESLISTING");
        tVoucher.DeleteSQL = @"
            DELETE FROM bdCOMMISSION WHERE SALESVOUCHERID IN ({0});
            DELETE FROM bdSALESVOUCHERDEDUCTION WHERE SALESVOUCHERID IN ({0});
            DELETE FROM bdSALESVOUCHER WHERE ID IN ({0});";
        l.Add(tVoucher);

        // ---- Commission
        l.Add(new BDTableDef("ConsultantCommission", "consultantCommissions", "bdCOMMISSION")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("salesVoucherId", "SALESVOUCHERID", BDType.ID))
            .Add(BDCol.Map("consultantId", "CONSULTANTID", BDType.ID))
            .Add(BDCol.Computed("ROLEID", commissionRole, "role"))
            .Add(BDCol.Map("introducedAmount", "INTRODUCEDAMOUNT", BDType.Float))
            .Add(BDCol.Map("introducedPercentage", "INTRODUCEDPERCENT", BDType.Float))
            .Add(BDCol.Map("propertyValueAmount", "PROPERTYAMOUNT", BDType.Float))
            .Add(BDCol.Map("propertyValuePercentage", "PROPERTYPERCENT", BDType.Float))
            .Add(BDCol.Map("splitAmount", "SPLITAMOUNT", BDType.Float))
            .Add(BDCol.Map("splitPercentage", "SPLITPERCENT", BDType.Float))
            .Require("salesVoucherId", "bdSALESVOUCHER"));

        // ---- Voucher deductions (REASON is the reason's name, looked up from commissionDeductionReasons)
        BDTableDef tDeduction = new BDTableDef("CommissionDeduction", "commissionDeductions", "bdSALESVOUCHERDEDUCTION")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("salesVoucherId", "SALESVOUCHERID", BDType.ID))
            .Add(BDCol.Map("amount", "AMOUNT", BDType.Float))
            .Add(BDCol.Computed("REASON", deductionReason, "commissionDeductionReasonId"))
            .Add(BDCol.Map("description", "DESCRIPTION", BDType.String))
            .Add(BDCol.Map("consultantCommissionId", "COMMISSIONID", BDType.ID).Zero())
            .Add(BDCol.Map("criteria", "CRITERIA", BDType.String))
            .Require("salesVoucherId", "bdSALESVOUCHER");
        tDeduction.NeedsReasons = true;
        l.Add(tDeduction);

        // ---- Listing expenses
        l.Add(new BDTableDef("SalesListingExpense", "salesListingExpenses", "bdSALESLISTINGEXPENSE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("salesListingId", "SALESLISTINGID", BDType.ID))
            .Add(BDCol.Map("receivedAmount", "RECEIVEDAMOUNT", BDType.Float))
            .Add(BDCol.Map("cost", "COST", BDType.Float))
            .Add(BDCol.Map("incGst", "INCGST", BDType.Bool))
            .Add(BDCol.Map("description", "DESCRIPTION", BDType.String))
            .Require("salesListingId", "bdSALESLISTING"));

        // ---- Contacts
        l.Add(new BDTableDef("ContactActivityType", "contactActivityTypes", "bdCONTACTACTIVITYTYPE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String))
            .Add(BDCol.Constant("ISACTIVE", "1", true, false)));

        l.Add(new BDTableDef("ContactCategoryType", "contactCategoryTypes", "bdCONTACTCATEGORYTYPE")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("name", "NAME", BDType.String))
            .Add(BDCol.Constant("ISACTIVE", "1", true, false)));

        BDTableDef tContact = new BDTableDef("Contact", "contacts", "bdCONTACT")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("firstName", "FIRSTNAME", BDType.String))
            .Add(BDCol.Map("lastName", "LASTNAME", BDType.String))
            .Add(BDCol.Map("jobTitle", "JOBTITLE", BDType.String))
            .Add(BDCol.Map("consultantId", "CONSULTANTID", BDType.ID))
            .Add(BDCol.Map("propertyId", "RESIDENTIALPROPERTYID", BDType.ID).Ref("bdPROPERTY"));
        tContact.ApplyDeletes = false;
        l.Add(tContact);

        // ---- Contact activity: only the activity types we report on, and only against a listing we hold
        BDTableDef tActivity = new BDTableDef("ContactActivity", "contactActivities", "bdCONTACTACTIVITY")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("propertyId", "PROPERTYID", BDType.ID))
            .Add(BDCol.Map("contactId", "CONTACTID", BDType.ID))
            .Add(BDCol.Map("contactActivityTypeId", "CONTACTACTIVITYTYPEID", BDType.ID))
            .Add(BDCol.Map("salesListingId", "SALESLISTINGID", BDType.ID))
            .Add(BDCol.Map("startDate", "STARTDATE", BDType.Date))
            .Add(BDCol.Map("endDate", "ENDDATE", BDType.Date))
            .Require("salesListingId", "bdSALESLISTING");
        tActivity.Filter = activityIsStored;
        tActivity.FilterFields = new string[] { "contactActivityTypeId" };
        l.Add(tActivity);

        // ---- Contact category (the agent contact counts are recalculated afterwards, as before)
        BDTableDef tCategory = new BDTableDef("ContactCategory", "contactCategories", "bdCONTACTCATEGORY")
            .Add(BDCol.Map("id", "ID", BDType.ID))
            .Add(BDCol.Map("consultantId", "CONSULTANTID", BDType.ID))
            .Add(BDCol.Map("contactId", "CONTACTID", BDType.ID))
            .Add(BDCol.Map("contactCategoryTypeId", "CONTACTCATEGORYTYPEID", BDType.ID));
        tCategory.AfterRun = iContactCategory.updateContactCounts;
        l.Add(tCategory);

        lTables = l;
        return lTables;
    }

    public static BDTableDef find(string Name) {
        foreach (BDTableDef t in getAll()) {
            if (string.Equals(t.Name, Name, StringComparison.OrdinalIgnoreCase))
                return t;
        }
        return null;
    }

    // ---- custom column / filter functions

    private static string consultantIsActive(JObject Item, BDRunContext Ctx) {
        JToken t = Item["archived"];
        bool blnArchived = t != null && t.Type == JTokenType.Boolean && (bool)t;
        return blnArchived ? "0" : "1";
    }

    /// <summary>
    /// The office IDs from web.config IncludedBnDOfficeIDs as a comma separated list ("3,5,1"), or "" when no filter is set
    /// </summary>
    public static string getIncludedOfficeList() {
        string szSetting = ConfigurationManager.AppSettings["IncludedBnDOfficeIDs"];
        if (string.IsNullOrWhiteSpace(szSetting))
            return "";
        List<string> lIDs = new List<string>();
        foreach (string s in szSetting.Split(',')) {
            int intID;
            if (int.TryParse(s.Trim(), out intID))
                lIDs.Add(intID.ToString());
        }
        return string.Join(",", lIDs.ToArray());
    }

    private static bool listingInIncludedOffice(JObject Item) {
        string szList = getIncludedOfficeList();
        if (szList == "")
            return true; // no filter configured
        JToken t = Item["officeId"];
        if (BDLiteral.isNull(t))
            return false;
        return ("," + szList + ",").IndexOf("," + Convert.ToInt32(((JValue)t).Value) + ",") >= 0;
    }

    private static bool consultantHasLastName(JObject Item) {
        return !string.IsNullOrWhiteSpace(BDLiteral.getString(Item["lastName"]));
    }

    /// <summary>
    /// Gross commission is stored ex GST. (Gears stores it inc GST, Paymaker never has.)
    /// </summary>
    private static string voucherGrossCommission(JObject Item, BDRunContext Ctx) {
        JToken t = Item["grossCommission"];
        if (BDLiteral.isNull(t))
            return "0";
        decimal dGross = BDLiteral.toDecimal(t);
        if (BDLiteral.getString(Item["grossCommissionCriteria"]) == "INC_GST")
            dGross = dGross / 1.1m;
        return dGross.ToString(CultureInfo.InvariantCulture);
    }

    private static string commissionRole(JObject Item, BDRunContext Ctx) {
        string szRole = (BDLiteral.getString(Item["role"]) ?? "").ToUpper();
        if (szRole == "MANAGE")
            return "2";
        if (szRole == "LIST")
            return "1";
        return "3"; // SELL and anything else
    }

    private static string deductionReason(JObject Item, BDRunContext Ctx) {
        JToken t = Item["commissionDeductionReasonId"];
        if (BDLiteral.isNull(t))
            return "NULL";
        string szName;
        if (Ctx.Reasons.TryGetValue(Convert.ToInt32(((JValue)t).Value), out szName))
            return "N'" + szName.Replace("'", "''") + "'";
        return "NULL";
    }

    /// <summary>
    /// The contact activity types (and only these) that we store - same list as the old import
    /// </summary>
    private static bool activityIsStored(JObject Item) {
        JToken t = Item["contactActivityTypeId"];
        if (BDLiteral.isNull(t))
            return false;
        int intType = Convert.ToInt32(((JValue)t).Value);
        return intType == 7 || intType == 9 || intType == 10 || intType == 11 || intType == 12 || intType == 13 || intType == 15 || intType == 17 || intType == 18;
    }
}

/// <summary>
/// Turns BoxDice JSON values into SQL literals (port of Gears' BDTableColumn.formatSqlLiteral)
/// </summary>
public static class BDLiteral {

    public static bool isNull(JToken t) {
        return t == null || t.Type == JTokenType.Null || t.Type == JTokenType.Undefined;
    }

    public static string getString(JToken t) {
        if (isNull(t))
            return null;
        JValue v = t as JValue;
        string s = v != null && v.Value != null ? Convert.ToString(v.Value, CultureInfo.InvariantCulture) : t.ToString();
        return s.Trim();
    }

    public static decimal toDecimal(JToken t) {
        JValue v = t as JValue;
        if (v != null && v.Value != null && (v.Type == JTokenType.Integer || v.Type == JTokenType.Float))
            return Convert.ToDecimal(v.Value, CultureInfo.InvariantCulture);
        return decimal.Parse(getString(t), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private static bool tryDate(JToken t, out DateTime Value) {
        Value = DateTime.MinValue;
        if (t.Type == JTokenType.Date) {
            Value = (DateTime)t;
            return true;
        }
        return DateTime.TryParse(getString(t), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out Value);
    }

    /// <summary>
    /// What to write for a missing value in a column that is NOT NULL
    /// </summary>
    private static string nullValue(BDSchemaCol Schema) {
        if (Schema == null || Schema.IsNullable)
            return "NULL";
        if (Schema.IsNumeric)
            return "0";
        if (Schema.IsText)
            return "N''";
        return "NULL";
    }

    public static string get(BDCol Col, JObject Item, BDSchemaCol Schema, BDRunContext Ctx) {
        if (Col.ConstantSQL != null)
            return Col.ConstantSQL;
        if (Col.Custom != null)
            return Col.Custom(Item, Ctx);

        JToken t = Item[Col.BDField];
        if (isNull(t)) {
            if (Col.ZeroIfNull)
                return "0";
            return nullValue(Schema);
        }

        switch (Col.Type) {
            case BDType.ID:
                int intID = Convert.ToInt32(((JValue)t).Value, CultureInfo.InvariantCulture);
                if (intID == 0 && Col.NullIfZero)
                    return "NULL";
                if (Col.RefTable != null)
                    return "(SELECT ID FROM " + Col.RefTable + " WHERE ID = " + intID + ")";
                return intID.ToString(CultureInfo.InvariantCulture);

            case BDType.Int:
                return Convert.ToInt32(toDecimal(t)).ToString(CultureInfo.InvariantCulture);

            case BDType.Float:
                return toDecimal(t).ToString(CultureInfo.InvariantCulture);

            case BDType.Bool:
                bool blnValue;
                if (t.Type == JTokenType.Boolean)
                    blnValue = (bool)t;
                else
                    blnValue = getString(t) == "1" || string.Equals(getString(t), "true", StringComparison.OrdinalIgnoreCase);
                return blnValue ? "1" : "0";

            case BDType.Date:
            case BDType.DateTime:
                DateTime dt;
                if (!tryDate(t, out dt))
                    throw new FormatException("Invalid date '" + getString(t) + "' in field '" + Col.BDField + "'");
                if (dt.Year < 1800)
                    return "NULL";
                if (Col.Type == BDType.Date)
                    return "'" + dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'";
                return "'" + dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture) + "'";

            default: // String
                return "N'" + getString(t).Replace("'", "''") + "'";
        }
    }
}

/// <summary>
/// What we need to know about a column of the target table
/// </summary>
public class BDSchemaCol {
    public bool IsNullable;
    public bool IsNumeric;
    public bool IsText;
}

/// <summary>
/// Talks to the BoxDice GraphQL client_api (port of Gears' FetchBDClient).
/// Credentials come from web.config: BDBaseAddress (optional), BDClientId, BDClientSecret, BDAgencyToken
/// </summary>
public class BDFetchClient {
    private string szBaseAddress;
    private string szClientId;
    private string szClientSecret;
    public string AgencyToken;
    private string szBearer = "";
    private DateTime dtTokenExpires = DateTime.MinValue;

    /// <summary>
    /// True when the credentials have been set up in web.config
    /// </summary>
    public static bool isConfigured() {
        return !string.IsNullOrWhiteSpace(ConfigurationManager.AppSettings["BDClientId"])
            && !string.IsNullOrWhiteSpace(ConfigurationManager.AppSettings["BDClientSecret"])
            && !string.IsNullOrWhiteSpace(ConfigurationManager.AppSettings["BDAgencyToken"]);
    }

    public BDFetchClient() {
        szBaseAddress = ConfigurationManager.AppSettings["BDBaseAddress"];
        if (string.IsNullOrWhiteSpace(szBaseAddress))
            szBaseAddress = "https://hub.boxdice.com.au";
        szBaseAddress = szBaseAddress.TrimEnd('/');
        szClientId = ConfigurationManager.AppSettings["BDClientId"];
        szClientSecret = ConfigurationManager.AppSettings["BDClientSecret"];
        AgencyToken = ConfigurationManager.AppSettings["BDAgencyToken"];
        if (!isConfigured())
            throw new Exception("The BoxDice API credentials (BDClientId, BDClientSecret, BDAgencyToken) have not been set in web.config.");
        ServicePointManager.SecurityProtocol = ServicePointManager.SecurityProtocol | (SecurityProtocolType)3072; // TLS 1.2
    }

    private class BDResponse {
        public int StatusCode;
        public string Body;
        public string RateLimitReset;
    }

    private BDResponse post(string Url, string Body, string ContentType, string Authorization) {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(Url);
        req.Method = "POST";
        req.ContentType = ContentType;
        req.Accept = "application/json";
        req.Timeout = 10 * 60 * 1000;
        if (Authorization != null)
            req.Headers["Authorization"] = Authorization;
        byte[] data = Encoding.UTF8.GetBytes(Body);
        req.ContentLength = data.Length;
        using (Stream s = req.GetRequestStream()) {
            s.Write(data, 0, data.Length);
        }

        BDResponse r = new BDResponse();
        HttpWebResponse resp = null;
        try {
            resp = (HttpWebResponse)req.GetResponse();
        } catch (WebException ex) {
            resp = ex.Response as HttpWebResponse;
            if (resp == null)
                throw;
        }
        using (resp) {
            r.StatusCode = (int)resp.StatusCode;
            r.RateLimitReset = resp.Headers["X-RateLimit-Reset"];
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) {
                r.Body = sr.ReadToEnd();
            }
        }
        return r;
    }

    private void getToken() {
        string szCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(szClientId) + ":" + Uri.EscapeDataString(szClientSecret)));
        BDResponse r = post(szBaseAddress + "/oauth/token?grant_type=client_credentials", "grant_type=client_credentials",
            "application/x-www-form-urlencoded", "Basic " + szCredentials);
        if (r.StatusCode != 200)
            throw new Exception("Could not get a BoxDice token: HTTP " + r.StatusCode);
        JObject o = JObject.Parse(r.Body);
        szBearer = Convert.ToString(o["access_token"]);
        if (string.IsNullOrEmpty(szBearer))
            throw new Exception("BoxDice did not return an access token");
        dtTokenExpires = DateTime.Now.AddMinutes(55);
    }

    /// <summary>
    /// Runs a GraphQL query and returns the parsed response. Retries rate limits, gateway errors and expired tokens (3 times).
    /// </summary>
    public JObject query(string Query, object Variables) {
        for (int intAttempt = 0; ; intAttempt++) {
            if (szBearer == "" || DateTime.Now > dtTokenExpires)
                getToken();

            string szBody = JsonConvert.SerializeObject(new { query = Query, variables = Variables, token = AgencyToken });
            BDResponse r = post(szBaseAddress + "/client_api?token=" + Uri.EscapeDataString(AgencyToken), szBody, "application/json", "Bearer " + szBearer);

            if (r.StatusCode == 200)
                return JObject.Parse(r.Body);

            if (intAttempt >= 3)
                throw new Exception("BoxDice API error: HTTP " + r.StatusCode);

            if (r.StatusCode == 429) {
                int intWait;
                if (!int.TryParse(r.RateLimitReset, out intWait) || intWait < 1)
                    intWait = 5;
                System.Threading.Thread.Sleep(Math.Min(intWait, 120) * 1000);
            } else if (r.StatusCode == 401) {
                szBearer = ""; // force a new token
            } else if (r.StatusCode == 502 || r.StatusCode == 504) {
                szBearer = "";
                System.Threading.Thread.Sleep(5000);
            } else {
                throw new Exception("BoxDice API error: HTTP " + r.StatusCode);
            }
        }
    }

    /// <summary>
    /// Fetches one page of a root. Throws if the API reports errors.
    /// </summary>
    public JObject fetchPage(string Root, string Fields, string Cursor, int Limit) {
        string szQuery = "query ($after: String, $limit: Int){" + Root + "(after: $after, limit: $limit) { cursor hasMore deletedIds items {" + Fields + "} } }";
        JObject o = query(szQuery, new { limit = Limit, after = Cursor });

        JArray errors = o["errors"] as JArray;
        if (errors != null && errors.Count > 0) {
            List<string> lMsg = new List<string>();
            foreach (JToken e in errors)
                lMsg.Add(Convert.ToString(e["message"]));
            throw new Exception(string.Join("; ", lMsg.ToArray()));
        }
        JObject data = o["data"] as JObject;
        JObject page = data == null ? null : data[Root] as JObject;
        if (page == null)
            throw new Exception("No data returned for " + Root);
        return page;
    }
}

/// <summary>
/// The import itself (port of Gears' BDImportProcess.performImport): cursor paging, batched writes,
/// cursor saved only after the page has been written, deletedIds processed after the writes.
/// </summary>
public static class BDFetchProcess {
    private const int PageSize = 1000;
    private const int BatchSize = 200;

    private static void ensureStateTable() {
        DB.runNonQuery(@"
            IF OBJECT_ID('bdFetchState') IS NULL
                CREATE TABLE bdFetchState(
                    TABLENAME varchar(60) NOT NULL PRIMARY KEY,
                    CURSOR_VALUE nvarchar(1000) NULL,
                    ISRUNNING bit NOT NULL DEFAULT 0,
                    LASTRUNAT datetime NULL,
                    LASTROWS int NULL,
                    LASTERROR nvarchar(1000) NULL)");
    }

    /// <summary>
    /// Forget the stored cursor so the next run re-fetches the table from the beginning. Null = all tables.
    /// </summary>
    public static void resetCursor(string Name) {
        ensureStateTable();
        if (string.IsNullOrEmpty(Name))
            DB.runNonQuery("UPDATE bdFetchState SET CURSOR_VALUE = NULL, ISRUNNING = 0");
        else
            DB.runNonQuery("UPDATE bdFetchState SET CURSOR_VALUE = NULL, ISRUNNING = 0 WHERE TABLENAME = '" + DB.escape(Name) + "'");
    }

    /// <summary>
    /// Same as BlimpsHelper.runFullImport: fetch everything, stamp LASTUPDATE then process the sales
    /// </summary>
    public static string runFull(bool UserUpdate) {
        APILog.addLog(APISource.BoxDice, "Starting import (GraphQL fetch)");
        string szResult = run(null, 0);
        if (szResult.IndexOf("FAILED") >= 0) {
            APILog.addLog(APISource.BoxDice, "Import finished with errors, sales not processed");
            return szResult;
        }

        AppConfigAdmin oConfigAdmin = new AppConfigAdmin();
        oConfigAdmin.addConfig("LASTUPDATE", "-1");
        oConfigAdmin.loadValuesFromDB();
        oConfigAdmin.updateConfigValueSQL("LASTUPDATE", Utility.formatDateTime(DateTime.Now));
        APILog.addLog(APISource.BoxDice, "Import completed");
        Sale.processBDImports(UserUpdate: UserUpdate);
        APILog.addLog(APISource.BoxDice, "Imported records processed");
        return szResult;
    }

    /// <summary>
    /// Imports the named tables (null = all, in dependency order). MaxSeconds stops between pages once exceeded
    /// (0 = no limit); the cursor is saved so the next run carries on.
    /// </summary>
    public static string run(string[] Names, int MaxSeconds) {
        StringBuilder sb = new StringBuilder();
        ensureStateTable();
        DateTime dtStart = DateTime.Now;
        BDRunContext ctx = new BDRunContext();
        ctx.Client = new BDFetchClient();

        List<BDTableDef> lRun = new List<BDTableDef>();
        foreach (BDTableDef t in BDTables.getAll()) {
            if (Names == null || Array.IndexOf(Names, t.Name) >= 0)
                lRun.Add(t);
        }

        foreach (BDTableDef t in lRun) {
            if (MaxSeconds > 0 && (DateTime.Now - dtStart).TotalSeconds > MaxSeconds) {
                sb.AppendLine(t.Name + ": not started - time limit reached, run again to continue");
                continue;
            }
            // Take the per-table lock (a lock older than an hour is assumed to be a crashed run)
            DB.runNonQuery("IF NOT EXISTS (SELECT 1 FROM bdFetchState WHERE TABLENAME = '" + t.Name + "') INSERT INTO bdFetchState(TABLENAME) VALUES('" + t.Name + "')");
            int intClaimed = DB.getScalar("UPDATE bdFetchState SET ISRUNNING = 1, LASTRUNAT = GETDATE() WHERE TABLENAME = '" + t.Name +
                "' AND (ISRUNNING = 0 OR LASTRUNAT < DATEADD(HOUR, -1, GETDATE())); SELECT @@ROWCOUNT", 0);
            if (intClaimed == 0) {
                sb.AppendLine(t.Name + ": skipped - an import is already running");
                continue;
            }

            string szError = "";
            string szSummary = "";
            try {
                if (t.NeedsReasons && ctx.Reasons.Count == 0)
                    loadReasons(ctx);
                szSummary = runTable(t, ctx, dtStart, MaxSeconds);
                if (t.AfterRun != null)
                    t.AfterRun();
            } catch (Exception ex) {
                szError = ex.Message;
            }

            DB.runNonQuery("UPDATE bdFetchState SET ISRUNNING = 0, LASTERROR = " + (szError == "" ? "NULL" : "'" + DB.escape(szError.Length > 900 ? szError.Substring(0, 900) : szError) + "'") +
                " WHERE TABLENAME = '" + t.Name + "'");
            if (szError != "") {
                APILog.addLog(APISource.BoxDice, "GraphQL fetch " + t.Name + " failed: " + (szError.Length > 400 ? szError.Substring(0, 400) : szError));
                sb.AppendLine(t.Name + ": FAILED - " + szError);
            } else {
                sb.AppendLine(t.Name + ": " + szSummary);
            }
        }
        return sb.ToString();
    }

    private static void loadReasons(BDRunContext ctx) {
        string szCursor = null;
        bool blnMore = true;
        while (blnMore) {
            JObject page = ctx.Client.fetchPage("commissionDeductionReasons", "id name", szCursor, PageSize);
            JArray items = page["items"] as JArray;
            if (items != null) {
                foreach (JToken i in items) {
                    string szName = BDLiteral.getString(i["name"]);
                    if (!BDLiteral.isNull(i["id"]) && szName != null)
                        ctx.Reasons[Convert.ToInt32(((JValue)i["id"]).Value)] = szName;
                }
            }
            szCursor = BDLiteral.getString(page["cursor"]);
            blnMore = page["hasMore"] != null && (bool)page["hasMore"];
        }
    }

    private static Dictionary<string, BDSchemaCol> loadSchema(string Table) {
        Dictionary<string, BDSchemaCol> d = new Dictionary<string, BDSchemaCol>(StringComparer.OrdinalIgnoreCase);
        using (DataSet ds = DB.runDataSet(string.Format(@"
            SELECT C.name AS COLNAME, T.name AS TYPENAME, C.is_nullable
            FROM sys.columns C JOIN sys.types T ON T.user_type_id = C.user_type_id
            WHERE C.object_id = OBJECT_ID('{0}')", Table))) {
            foreach (DataRow dr in ds.Tables[0].Rows) {
                string szType = Convert.ToString(dr["TYPENAME"]).ToLower();
                BDSchemaCol c = new BDSchemaCol();
                c.IsNullable = Convert.ToBoolean(dr["is_nullable"]);
                c.IsNumeric = szType == "int" || szType == "smallint" || szType == "tinyint" || szType == "bigint" || szType == "float" ||
                    szType == "real" || szType == "decimal" || szType == "numeric" || szType == "money" || szType == "bit";
                c.IsText = szType.IndexOf("char") >= 0 || szType == "text" || szType == "ntext";
                d[Convert.ToString(dr["COLNAME"])] = c;
            }
        }
        if (d.Count == 0)
            throw new Exception("Table " + Table + " was not found");
        return d;
    }

    private static HashSet<int> loadIDs(string Table, string Where) {
        HashSet<int> h = new HashSet<int>();
        using (SqlDataReader r = DB.runReader("SELECT ID FROM " + Table + " WITH (NOLOCK) " + Where)) {
            while (r.Read())
                h.Add(Convert.ToInt32(r[0]));
        }
        return h;
    }

    /// <summary>
    /// The parent rows a child may attach to. When IncludedBnDOfficeIDs is set only listings in those offices (and their
    /// vouchers) count, so rows already in the tables from other offices don't pull their children in.
    /// </summary>
    private static HashSet<int> getRefSet(BDRunContext ctx, string Table) {
        HashSet<int> h;
        if (!ctx.RefSets.TryGetValue(Table, out h)) {
            string szOffices = BDTables.getIncludedOfficeList();
            string szWhere = "";
            if (szOffices != "") {
                if (string.Equals(Table, "bdSALESLISTING", StringComparison.OrdinalIgnoreCase))
                    szWhere = "WHERE OFFICEID IN (" + szOffices + ")";
                else if (string.Equals(Table, "bdSALESVOUCHER", StringComparison.OrdinalIgnoreCase))
                    szWhere = "WHERE SALESLISTINGID IN (SELECT ID FROM bdSALESLISTING WHERE OFFICEID IN (" + szOffices + "))";
            }
            h = loadIDs(Table, szWhere);
            ctx.RefSets[Table] = h;
        }
        return h;
    }

    private static string runTable(BDTableDef t, BDRunContext ctx, DateTime dtStart, int MaxSeconds) {
        Dictionary<string, BDSchemaCol> schema = loadSchema(t.Table);
        HashSet<int> existing = loadIDs(t.Table, "");
        string szFields = t.getFieldList();
        string szCursor = DB.getScalar("SELECT CURSOR_VALUE FROM bdFetchState WHERE TABLENAME = '" + t.Name + "'", "");
        if (szCursor == "")
            szCursor = null;

        int intRows = 0, intSkipped = 0, intDeleted = 0, intPages = 0, intErrors = 0;
        string szFirstError = "";
        bool blnMore = true;

        while (blnMore) {
            if (MaxSeconds > 0 && (DateTime.Now - dtStart).TotalSeconds > MaxSeconds)
                return string.Format("PAUSED at time limit - {0} rows, {1} skipped, {2} deleted - run again to continue", intRows, intSkipped, intDeleted);

            JObject page = ctx.Client.fetchPage(t.Root, szFields, szCursor, PageSize);
            intPages++;

            List<string> lStatements = new List<string>();
            JArray items = page["items"] as JArray;
            if (items != null) {
                foreach (JToken tok in items) {
                    JObject item = tok as JObject;
                    if (item == null || BDLiteral.isNull(item["id"]))
                        continue;
                    if (t.Filter != null && !t.Filter(item)) {
                        intSkipped++;
                        continue;
                    }
                    if (!hasRequiredParents(t, item, ctx)) {
                        intSkipped++;
                        continue;
                    }
                    int intID = Convert.ToInt32(((JValue)item["id"]).Value);
                    bool blnExists = existing.Contains(intID);
                    try {
                        lStatements.Add(buildStatement(t, item, intID, blnExists, schema, ctx));
                    } catch (Exception ex) {
                        intErrors++;
                        if (szFirstError == "")
                            szFirstError = "ID " + intID + ": " + ex.Message;
                        continue;
                    }
                    existing.Add(intID);
                    intRows++;
                }
            }

            // Write before the cursor is saved, so a crash can never move the cursor past unwritten rows
            string szBatchError = flush(lStatements, ref intErrors);
            if (szFirstError == "")
                szFirstError = szBatchError;

            // deletes run after the inserts / updates
            JArray deleted = page["deletedIds"] as JArray;
            if (t.ApplyDeletes && deleted != null && deleted.Count > 0) {
                List<string> lIDs = new List<string>();
                foreach (JToken d in deleted) {
                    int intDeletedID = Convert.ToInt32(((JValue)d).Value);
                    lIDs.Add(intDeletedID.ToString());
                    existing.Remove(intDeletedID);
                }
                string szIDList = string.Join(",", lIDs.ToArray());
                string szDelete = t.DeleteSQL != null ? t.DeleteSQL : "DELETE FROM " + t.Table + " WHERE ID IN ({0})";
                DB.runNonQuery(szDelete.Replace("{0}", szIDList));
                intDeleted += lIDs.Count;
            }

            szCursor = BDLiteral.getString(page["cursor"]);
            if (szCursor != null)
                DB.runNonQuery("UPDATE bdFetchState SET CURSOR_VALUE = '" + DB.escape(szCursor) + "', LASTROWS = " + intRows + " WHERE TABLENAME = '" + t.Name + "'");
            blnMore = page["hasMore"] != null && (bool)page["hasMore"];
        }

        if (intErrors > 0)
            APILog.addLog(APISource.BoxDice, "GraphQL fetch " + t.Name + ": " + intErrors + " rows failed. First: " + (szFirstError.Length > 300 ? szFirstError.Substring(0, 300) : szFirstError));
        return string.Format("{0} rows in {1} pages, {2} skipped (filtered / parent missing), {3} deleted, {4} failed{5}", intRows, intPages, intSkipped, intDeleted, intErrors,
            szFirstError == "" ? "" : " (first: " + szFirstError + ")");
    }

    private static bool hasRequiredParents(BDTableDef t, JObject item, BDRunContext ctx) {
        foreach (BDRequiredRef r in t.RequiredRefs) {
            JToken tok = item[r.Field];
            if (BDLiteral.isNull(tok))
                return false;
            int intID = Convert.ToInt32(((JValue)tok).Value);
            if (intID <= 0 || !getRefSet(ctx, r.Table).Contains(intID))
                return false;
        }
        return true;
    }

    /// <summary>
    /// One INSERT or UPDATE statement for the row
    /// </summary>
    private static string buildStatement(BDTableDef t, JObject item, int ID, bool blnExists, Dictionary<string, BDSchemaCol> schema, BDRunContext ctx) {
        List<string> lCols = new List<string>();
        List<string> lValues = new List<string>();
        List<string> lSets = new List<string>();
        List<string> lCompareCols = new List<string>();
        List<string> lCompareValues = new List<string>();

        foreach (BDCol c in t.Cols) {
            BDSchemaCol sc;
            schema.TryGetValue(c.Column, out sc);
            string szValue = BDLiteral.get(c, item, sc, ctx);
            bool blnIsID = string.Equals(c.Column, "ID", StringComparison.OrdinalIgnoreCase);

            if (!blnExists) {
                if (c.UpdateOnly)
                    continue;
                lCols.Add("[" + c.Column + "]");
                lValues.Add(szValue);
            } else {
                if (blnIsID || c.InsertOnly)
                    continue;
                lSets.Add("[" + c.Column + "] = " + szValue);
                if (!c.UpdateOnly) {
                    lCompareCols.Add("[" + c.Column + "]");
                    lCompareValues.Add(szValue);
                }
            }
        }

        if (!blnExists)
            return "INSERT INTO " + t.Table + " (" + string.Join(",", lCols.ToArray()) + ") VALUES (" + string.Join(",", lValues.ToArray()) + ");";

        string szSQL = "UPDATE " + t.Table + " SET " + string.Join(",", lSets.ToArray()) + " WHERE ID = " + ID;
        if (t.ChangeDetect && lCompareCols.Count > 0) {
            // NULL safe "has anything changed" test, so unchanged rows aren't touched (or flagged ISMODIFIED)
            List<string> lChanged = new List<string>();
            for (int i = 0; i < lCompareCols.Count; i++) {
                if (lCompareValues[i] == "NULL")
                    lChanged.Add(lCompareCols[i] + " IS NOT NULL");
                else
                    lChanged.Add("(" + lCompareCols[i] + " <> " + lCompareValues[i] + " OR " + lCompareCols[i] + " IS NULL)");
            }
            szSQL += " AND (" + string.Join(" OR ", lChanged.ToArray()) + ")";
        }
        return szSQL + ";";
    }

    /// <summary>
    /// Writes the statements in batches. If a batch fails, it is retried statement by statement so one
    /// bad row (e.g. a foreign key problem) doesn't lose the rest - the failing rows are counted and the first error returned.
    /// </summary>
    private static string flush(List<string> lStatements, ref int intErrors) {
        string szFirstError = "";
        for (int i = 0; i < lStatements.Count; i += BatchSize) {
            int intCount = Math.Min(BatchSize, lStatements.Count - i);
            string[] batch = new string[intCount];
            lStatements.CopyTo(i, batch, 0, intCount);
            try {
                DB.runNonQuery(string.Join(" ", batch));
            } catch (Exception) {
                foreach (string szSQL in batch) {
                    try {
                        DB.runNonQuery(szSQL);
                    } catch (Exception ex) {
                        intErrors++;
                        if (szFirstError == "")
                            szFirstError = ex.Message;
                    }
                }
            }
        }
        return szFirstError;
    }
}

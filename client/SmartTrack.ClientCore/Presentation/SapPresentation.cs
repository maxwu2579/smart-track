namespace SmartTrack.ClientCore.Presentation;

/// <summary>Plain-English texts for the fixed codes of the picklist import and the automatic export.</summary>
public static class SapPresentation
{
    public static string ErrorText(string? code) => code switch
    {
        null or "" => "none",
        "incoming_unavailable" => "the incoming folder cannot be read",
        "read_failed" => "a file could not be read",
        "move_failed" => "a file could not be moved (held open by another program?)",
        "internal_error" => "internal error; see the backend log",
        "folder_unavailable" => "the outgoing or staging folder is not available",
        "template_missing" => "the export template was deleted",
        "template_not_csv" => "the export template is not CSV",
        "write_failed" => "the file could not be written or moved",
        "stored_value_not_exportable" => "a recorded value cannot be written to CSV",
        "export_too_large" => "the batch exceeds the 100 000-row export limit; nothing was exported",
        _ when code.StartsWith("rejected:", StringComparison.Ordinal) => "last file refused: " + PicklistErrorText(code["rejected:".Length..]),
        _ => code,
    };

    public static string PicklistErrorText(string code) => code switch
    {
        "file_too_large" => "larger than 5 MB",
        "not_utf8" => "not UTF-8 text",
        "bad_header" => "the header is not SAP, DN NUMBER, CUSTOMER",
        "too_many_rows" => "more than 10 000 rows",
        "bad_column_count" => "a row does not have 3 columns",
        "bad_sap_code" => "a SAP code is not 6 digits",
        "bad_dn_number" => "a DN number is empty or too long",
        "bad_customer" => "a customer is empty or too long",
        "conflicting_sap_code" => "one SAP code has two different DN numbers or customers",
        "bad_csv" => "the CSV cannot be read",
        "no_rows" => "no rows",
        "file_name_too_long" => "the file name is too long",
        _ => code,
    };
}

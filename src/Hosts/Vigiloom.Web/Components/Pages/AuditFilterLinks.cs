namespace Vigiloom.Web.Components.Pages;

internal static class AuditFilterLinks
{
    public static QueryString Query(HttpRequest request) =>
        QueryString.Create(request.Query.Where(field => field.Key is "source" or "from" or "to" or "page"));
}

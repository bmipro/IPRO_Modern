namespace IPRO.Web.Infrastructure;

// 683 (W05-11): the e-card and e-letter forms post one value per ticked client, and the framework reads at most
// 1,024 values from a form unless told otherwise. This is the "otherwise" for those two forms: room for the largest
// contact list a plan allows, and still a limit.
public static class SendForms
{
    public const int MostFormValues = 20_000;
}

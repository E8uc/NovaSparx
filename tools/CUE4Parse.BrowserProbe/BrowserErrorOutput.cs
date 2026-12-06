using System.Runtime.InteropServices.JavaScript;

// Browser stack traces drop the exception text, so it is sent across separately.
internal static partial class BrowserErrorOutput
{
    [JSImport("report", "error-view")]
    private static partial void Send(string message);

    public static void Report(Exception error)
    {
        try
        {
            var text = error.GetBaseException().GetType().Name + ": " + error.GetBaseException().Message;
            Send(text.Length > 2000 ? text[..2000] : text);
        }
        catch
        {
            // The original error still reaches the page.
        }
    }
}

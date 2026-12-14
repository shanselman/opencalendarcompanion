using System.Text.Json;

namespace Companion;

// An error whose message was written for a person to read, in this app's own words. Throwing this is the
// only way to get a sentence into the popup's error line verbatim: FriendlyError treats every other
// exception as a developer artefact, which is what an exception message is.
public sealed class UserFacingException(string message) : Exception(message);

// Turns an exception into the one sentence a person can act on.
//
// The popup prints whatever string it is given, so without this the user reads our internals: "The request
// was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing", or "Response status code
// does not indicate success: 429 (Too Many Requests)". Neither is actionable, and the first tells them
// about a number in our source code. The full exception still goes to Debug.WriteLine at the sink.
//
// Deliberately no exception *text* in any output: the mapping is by type only. Exception messages carry
// request URLs, parameter names and sometimes values, and a message we have not read is not something to
// show anyone.
public static class FriendlyError
{
    const string Unreachable = "Couldn't reach Microsoft 365. Check your connection, then try again.";
    const string UnexpectedAnswer = "Microsoft 365 answered in a way we didn't expect. Try again in a moment.";
    const string Fault = "Something went wrong. Try again, and if it keeps happening restart the app.";

    public static string Message(Exception error) => error switch
    {
        UserFacingException => error.Message, // already written for this audience
        // OperationCanceledException covers TaskCanceledException, which is what a timed-out HttpClient
        // surfaces. HttpRequestException is what EnsureSuccessStatusCode throws, and its text is only the
        // status line; a 401 there means the captured token stopped working, which the sign-in prompt
        // already handles by asking for a new one, so there is nothing more specific to say here.
        HttpRequestException or OperationCanceledException or System.Net.Sockets.SocketException => Unreachable,
        JsonException => UnexpectedAnswer,
        _ => Fault,
    };
}

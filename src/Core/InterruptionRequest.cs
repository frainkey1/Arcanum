using System.Text.RegularExpressions;

namespace Arcanum.Core;

public enum InterruptionKind { None, Phrase, Command }

public static class InterruptionRequest
{
    private static readonly Regex Prefix = new(
        @"^(?:(?:can you|could you|would you|will you|i want you to|i need you to|i think|please|pls|actually|okay|ok|thanks|thank you)[ ,–—]+)+",
        RegexOptions.NonBacktracking);
    private static readonly Regex Suffix = new(
        @"(?:[ ,–—]+(?:please|pls|thanks|thank you))+$",
        RegexOptions.NonBacktracking);

    private static readonly HashSet<string> Phrases =
    [
        // Stop the active operation.
        "stop", "stop now", "stop it", "stop right there", "stop there",
        "stop generating", "stop responding", "stop answering", "stop this reply", "stop this response", "stop the model",
        "cancel", "cancel it", "cancel that", "cancel this reply", "cancel this response", "cancel generation",
        "interrupt", "interrupt this reply", "interrupt this response", "abort", "abort that",
        "don't continue", "do not continue", "no need to continue", "you can stop", "you can stop now",
        "we can stop here", "we can stop there", "let's stop here", "let's stop there",
        "would you mind stopping", "would you mind pausing", "would you mind waiting", "would you mind holding on",

        // Ask for time or the floor.
        "hold", "hold on", "hold up", "hold off", "hold tight", "hold that thought", "put that on hold",
        "hold on a sec", "hold on a second", "hold on a moment", "hold on a minute",
        "hold on for a second", "hold on for a moment", "hold on for a minute", "hold for a moment",
        "hang on", "hang on a sec", "hang on a second", "hang on a moment", "hang on a minute", "hang tight",
        "pause", "pause that", "pause here", "pause for now", "pause for a moment", "let's pause",
        "wait", "wait up", "wait here", "wait a sec", "wait a second", "wait a moment", "wait a minute",
        "wait for a second", "wait for a moment", "wait for a minute", "wait a bit",
        "wait until i say go", "wait until i say continue", "wait until i'm ready", "wait until i ask",
        "stand by", "standby", "stand by for a moment",
        "one sec", "one second", "one moment", "one minute", "just a sec", "just a second", "just a moment",
        "just a minute", "give me a sec", "give me a second", "give me a moment", "give me a minute",
        "give me a bit", "gimme a sec", "bear with me", "be right back", "brb",
        "let me finish", "let me think", "let me think about it",
        "don't answer yet", "don't respond yet", "don't start yet", "not yet", "hold off for now",

        // Drop the request or wrap up politely.
        "never mind", "nevermind", "forget it", "forget that", "skip", "skip it", "skip that", "drop it", "drop that",
        "leave it", "leave it for now", "leave it there", "leave it at that", "let's leave it there",
        "let's leave it at that", "no need", "no need to reply", "don't worry about it", "don't bother", "no thanks",
        "that's all", "that's all for now", "that's it", "that's enough", "that's enough for now",
        "enough", "enough for now", "that'll do", "that will do", "this is enough", "i have enough",
        "done", "finished", "all done", "all set", "i'm done", "i'm finished", "we're done", "we're done here",
        "good for now", "we're good for now", "i'm good for now", "i'm all set", "we're all set",
        "call it a day", "let's call it a day", "let's stop for now", "we can stop for now", "let's pick this up later",

        // Leave room for a different direction.
        "reset", "start over", "let's start over", "start again", "let's start again", "clear",
        "new topic", "change the topic", "switch topics", "change the subject", "switch gears", "let's switch gears",
        "move on", "let's move on", "next topic", "let's talk about something else", "something else"
    ];

    public static InterruptionKind Classify(string text)
    {
        var request = string.Join(' ', text.Replace('’', '\'').Replace('‘', '\'')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .TrimEnd(' ', '.', '!', '?', '…')
            .ToLowerInvariant();

        if (request is "/stop" or "/pause" or "/hold" or "/wait" or "/cancel" or "/interrupt" or "/abort")
            return InterruptionKind.Command;
        if (Phrases.Contains(request))
            return InterruptionKind.Phrase;

        // Remove conversational framing, then require a complete phrase.
        request = Prefix.Replace(request, "");
        request = Suffix.Replace(request, "");
        return Phrases.Contains(request) ? InterruptionKind.Phrase : InterruptionKind.None;
    }
}

using System.Reflection;
using Missum.Core.Contracts;
using Missum.Core.Models;

namespace Missum.Tests;

/// <summary>
/// A chat repository without sessions for broker tests that need no chats. The broker looks up every session for
/// the Missum lock of company runs; here it finds none, as for a session the company did not start.
/// </summary>
public class EmptyChatRepository : DispatchProxy
{
    internal static IChatRepository Create() => Create<IChatRepository, EmptyChatRepository>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
    {
        nameof(IChatRepository.GetSessionAsync) => Task.FromResult<ChatSession?>(null),
        _ => throw new NotSupportedException("Die leere Sitzungsverwaltung bietet " + targetMethod?.Name + " nicht an."),
    };
}

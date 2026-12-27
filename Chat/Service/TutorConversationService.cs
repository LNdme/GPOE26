using System.Runtime.CompilerServices;
using Chat.Data;
using Chat.Model;
using GPOE26.Agent.Abstractions;
using GPOE26.ServiceDefaults.Llm;
using GPOE26.Workspaces.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Chat.Service;

public abstract record TutorStreamEvent;
public sealed record TutorStreamStatus(string Text) : TutorStreamEvent;
public sealed record TutorStreamDelta(string Text) : TutorStreamEvent;
public sealed record TutorStreamCompleted(AskTutorResponse Response) : TutorStreamEvent;
public sealed record TutorStreamError(string Message) : TutorStreamEvent;

public sealed record TutorStreamPreparation(
    IAsyncEnumerable<TutorStreamEvent>? Stream,
    int? ErrorStatus,
    string? ErrorMessage)
{
    public static TutorStreamPreparation Ready(IAsyncEnumerable<TutorStreamEvent> stream) => new(stream, null, null);
    public static TutorStreamPreparation Failure(int status, string message) => new(null, status, message);
}

public sealed class TutorConversationService(
    TutorContext db,
    PlatformClients platform,
    IAgentRuntime runtime,
    TutorCourseToolContext courseToolContext,
    TutorCourseToolExecutor toolExecutor,
    IAgentProfileRouter profileRouter,
    CourseIndex? courseIndex = null,
    AgentContextService? agentContext = null)
{
    private const int HistoryForModel = 16;
    private const string UnavailableMessage =
        "Le tuteur ne répond pas pour le moment. Ta question n'a pas été perdue : réessaie dans un instant.";

    private sealed record PreparedRun(
        Guid UserId,
        TutorConversation Conversation,
        CourseRef? Course,
        string Text,
        TutorImage? Image,
        AgentRunRequest RunRequest);

    public async Task<TutorAskOutcome> AskAsync(
        Guid userId,
        WorkspaceTokenContext workspace,
        string? learnerLevel,
        Guid courseId,
        AskTutorRequest request,
        CancellationToken cancellationToken)
    {
        var (errorStatus, errorMessage, prepared) = await PrepareAsync(
            userId, workspace, learnerLevel, courseId, request, cancellationToken);
        if (prepared is null)
            return TutorAskOutcome.Failure(errorStatus!.Value, errorMessage!);

        AgentRunResult result;
        try
        {
            result = await runtime.RunToCompletionAsync(
                prepared.RunRequest,
                toolExecutor,
                cancellationToken);
        }
        catch (AgentRuntimeException)
        {
            return TutorAskOutcome.Failure(502, UnavailableMessage);
        }

        var cleanedAnswer = LlmClient.StripThinking(result.Answer)?.Trim();
        if (string.IsNullOrWhiteSpace(cleanedAnswer))
            return TutorAskOutcome.Failure(502, UnavailableMessage);

        var response = await SaveExchangeAsync(prepared, cleanedAnswer, model: null, cancellationToken);
        return TutorAskOutcome.Success(response);
    }

    /// <summary>
    /// Valide la question avant l'ouverture du flux HTTP, puis renvoie un flux incrémental d'événements
    /// (statuts d'outils, deltas de texte, enregistrement final ou erreur).
    /// </summary>
    public async Task<TutorStreamPreparation> PrepareStreamAsync(
        Guid userId,
        WorkspaceTokenContext workspace,
        string? learnerLevel,
        Guid courseId,
        AskTutorRequest request,
        CancellationToken cancellationToken)
    {
        var (errorStatus, errorMessage, prepared) = await PrepareAsync(
            userId, workspace, learnerLevel, courseId, request, cancellationToken);
        if (prepared is null)
            return TutorStreamPreparation.Failure(errorStatus!.Value, errorMessage!);

        return TutorStreamPreparation.Ready(ExecuteStreamAsync(prepared, cancellationToken));
    }

    private async IAsyncEnumerable<TutorStreamEvent> ExecuteStreamAsync(
        PreparedRun prepared,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? lastModel = null;
        string? completedAnswer = null;
        string? failureMessage = null;

        var enumerator = runtime.RunAsync(prepared.RunRequest, toolExecutor, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (AgentRuntimeException)
                {
                    failureMessage = UnavailableMessage;
                    break;
                }

                if (!moved) break;

                switch (enumerator.Current)
                {
                    case AgentModelAttemptStarted started:
                        lastModel = started.Model;
                        break;
                    case AgentToolExecutionStarted tool:
                        yield return new TutorStreamStatus(ToolStatusLabel(tool.ToolName));
                        break;
                    case AgentTextDelta delta when !string.IsNullOrEmpty(delta.Text):
                        yield return new TutorStreamDelta(delta.Text);
                        break;
                    case AgentRunCompleted done:
                        completedAnswer = done.Result.Answer;
                        break;
                    case AgentRunFailed:
                        failureMessage = UnavailableMessage;
                        break;
                }
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }

        if (failureMessage is not null || string.IsNullOrWhiteSpace(completedAnswer))
        {
            yield return new TutorStreamError(failureMessage ?? UnavailableMessage);
            yield break;
        }

        var cleaned = LlmClient.StripThinking(completedAnswer)?.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            yield return new TutorStreamError(UnavailableMessage);
            yield break;
        }

        var saved = await SaveExchangeAsync(prepared, cleaned, lastModel, cancellationToken);
        yield return new TutorStreamCompleted(saved);
    }

    private static string ToolStatusLabel(string toolName) => toolName switch
    {
        AgentToolNames.ReadCurrentCourse => "Lecture du cours et des documents sources…",
        AgentToolNames.SimulationValidate => "Validation du scénario de simulation…",
        AgentToolNames.CodeRunPython => "Exécution du code Python dans le bac à sable…",
        AgentToolNames.McpRead => "Consultation d'une extension MCP autorisée…",
        AgentToolNames.StudyReadContext => "Lecture de vos carnets d'étude et projets…",
        AgentToolNames.StudySaveNote => "Enregistrement dans vos notes d'étude…",
        AgentToolNames.StudyUpdateProject => "Mise à jour de votre atelier projet…",
        _ => $"Exécution de l'outil {toolName}…"
    };

    private async Task<(int? ErrorStatus, string? ErrorMessage, PreparedRun? Prepared)> PrepareAsync(
        Guid userId,
        WorkspaceTokenContext workspace,
        string? learnerLevel,
        Guid courseId,
        AskTutorRequest request,
        CancellationToken cancellationToken)
    {
        var text = request.Message?.Trim() ?? "";
        if (text.Length == 0 && request.ImageId is null)
            return (400, "Écris ta question ou joins une photo.", null);
        if (text.Length > 4000)
            return (400, "Ta question est trop longue (4 000 caractères au maximum).", null);
        // Formule et quota d'IA : vérifiés par la route (AiQuota, fonction tutor-ai) avant d'appeler ce service

        var free = TutorConversation.IsFree(courseId);
        CourseRef? course = null;
        if (!free)
        {
            course = await platform.CourseAsync(courseId, cancellationToken);
            if (course is null || course.Id != courseId)
                return (404, "Cours introuvable.", null);
            courseToolContext.AuthorizeCourse(userId, course);
        }

        TutorImage? image = null;
        if (request.ImageId is { } imageId)
        {
            image = await db.Images.FirstOrDefaultAsync(
                item => item.Id == imageId && item.UserId == userId,
                cancellationToken);
            if (image is null)
                return (404, "Photo introuvable : envoie-la de nouveau.", null);
        }

        var conversation = await db.Conversations
            .Include(item => item.Messages.OrderBy(message => message.CreatedAt))
            .FirstOrDefaultAsync(
                item => item.UserId == userId &&
                        item.CourseId == courseId &&
                        (item.WorkspaceId == workspace.WorkspaceId ||
                         (workspace.IsPersonal && item.WorkspaceId == null)),
                cancellationToken);
        if (conversation is null)
        {
            conversation = new TutorConversation
            {
                UserId = userId,
                WorkspaceId = workspace.WorkspaceId,
                CourseId = courseId
            };
            db.Conversations.Add(conversation);
        }
        else
        {
            conversation.WorkspaceId ??= workspace.WorkspaceId;
        }

        conversation.CourseTitle = course?.Title ?? TutorConversation.FreeTitle;
        conversation.Subject = course?.Subject;

        var profile = profileRouter.Resolve(request.ProfileId);
        if (course is null)
        {
            profile = profile with
            {
                AllowedToolNames = profile.AllowedToolNames
                    .Where(name => !string.Equals(name, AgentToolNames.ReadCurrentCourse, StringComparison.Ordinal))
                    .ToArray()
            };
        }

        if (profile.AllowedToolNames.Contains(AgentToolNames.McpRead, StringComparer.Ordinal))
            await toolExecutor.PrepareMcpToolsAsync(cancellationToken);

        var availableToolNames = toolExecutor.Tools
            .Select(tool => tool.Name)
            .ToHashSet(StringComparer.Ordinal);
        profile = profile with
        {
            AllowedToolNames = profile.AllowedToolNames
                .Where(availableToolNames.Contains)
                .ToArray()
        };

        if (text.Length == 0)
            text = "Voici ma copie : peux-tu vérifier ma démarche ?";

        var learnerProfile = agentContext is not null
            ? await agentContext.ProfileAsync(cancellationToken)
            : null;
        var resolvedLevel = !string.IsNullOrWhiteSpace(learnerLevel) ? learnerLevel : learnerProfile?.Level;
        var resolvedLanguage = AgentPrompts.DefaultLanguage(learnerProfile);

        string? referenceContent = null;
        if (course is not null)
        {
            var excerpt = courseIndex is not null
                ? await courseIndex.SelectAsync(course, text, cancellationToken)
                : AgentPrompts.SelectCourse(course.FullText(), text);
            var evidence = string.IsNullOrWhiteSpace(excerpt.Text)
                ? "[Aucun contenu de cours ou document source accessible n'est disponible.]"
                : excerpt.Text;
            referenceContent = evidence + "\n\n" + AgentPrompts.CourseEvidenceRules
                + (excerpt.Note is { } note ? $"\n\nÀ savoir : {note}" : "");
        }

        var history = conversation.Messages.TakeLast(HistoryForModel)
            .Select(message => new AgentMessage(
                message.Role == "assistant" ? AgentMessageRole.Assistant : AgentMessageRole.User,
                message.ImageId is null ? message.Content : $"{message.Content}\n[photo de copie jointe]"))
            .ToList();

        var runRequest = new AgentRunRequest(
            Guid.NewGuid().ToString("N"),
            conversation.Id,
            profile,
            new AgentPresentationContext(
                LearnerLevel: resolvedLevel,
                Subject: course?.Subject,
                CourseTitle: course?.Title ?? TutorConversation.FreeTitle,
                Language: resolvedLanguage,
                ReferenceContent: referenceContent),
            history,
            text,
            image is null
                ? []
                : [new AgentAttachment(image.ContentType, image.Data)]);

        return (null, null, new PreparedRun(userId, conversation, course, text, image, runRequest));
    }

    private async Task<AskTutorResponse> SaveExchangeAsync(
        PreparedRun prepared,
        string answerText,
        string? model,
        CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var question = new TutorMessage
        {
            ConversationId = prepared.Conversation.Id,
            Role = "user",
            Content = prepared.Text,
            ImageId = prepared.Image?.Id,
            CreatedAt = now
        };
        var answer = new TutorMessage
        {
            ConversationId = prepared.Conversation.Id,
            Role = "assistant",
            Content = answerText,
            Model = model,
            CreatedAt = now.AddMilliseconds(1)
        };
        db.Messages.AddRange(question, answer);
        prepared.Conversation.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        if (prepared.Course is { } course && agentContext is not null)
            await agentContext.TouchCourseAsync(prepared.UserId, course.Id, course.Title, course.Subject, cancellationToken);

        return new AskTutorResponse(
            new TutorMessageDto(question),
            new TutorMessageDto(answer));
    }
}

public sealed record TutorAskOutcome(AskTutorResponse? Response, int? ErrorStatus, string? ErrorMessage)
{
    public static TutorAskOutcome Success(AskTutorResponse response) => new(response, null, null);

    public static TutorAskOutcome Failure(int status, string message) => new(null, status, message);
}

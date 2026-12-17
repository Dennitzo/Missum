namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunRepository
{
    // Check durable receipts belonging to this run. Context compaction or a restart must not
    // turn an outstanding screenshot into an apparent verification.
    internal Task<string?> GetBlenderCompletionRepairAsync(string runId, CancellationToken cancellationToken) =>
        // blender.skill zählt nur mit visualCheck.required, also bei Läufen, die die Szene ändern.
        GetIntegrationCompletionRepairAsync(runId, "blender.status",
            ["blender.scene.edit", "blender.custom.run", "blender.skill"],
            "blender.skill, blender.scene.edit oder blender.custom.run", "blender.view.capture", cancellationToken);

    internal Task<string?> GetUnrealCompletionRepairAsync(string runId, CancellationToken cancellationToken) =>
        GetIntegrationCompletionRepairAsync(runId, "unreal.status",
            ["unreal.actor", "unreal.material", "unreal.level", "unreal.blueprint", "unreal.camera",
             "unreal.light", "unreal.asset", "unreal.python", "unreal.toolset", "unreal.landscape", "unreal.ui"],
            "unreal.actor, unreal.material oder dem passenden Unreal-Werkzeug", "unreal.view.capture", cancellationToken);

    private async Task<string?> GetIntegrationCompletionRepairAsync(string runId, string statusTool,
        string[] mutationTools, string editTool, string captureTool,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var mutationFilter = string.Join(", ", mutationTools.Select(static (_, index) => $"$mutation{index}"));
        command.CommandText = $$"""
            WITH receipts AS (
                SELECT r.rowid AS sequence, p.name, r.result_json AS payload
                FROM client_tool_results r JOIN client_tool_proposals p ON p.proposal_id=r.proposal_id
                WHERE r.run_id=$run AND p.run_id=$run
                  AND p.name IN ($status, $capture, {{mutationFilter}})
                  AND json_extract(r.result_json,'$.status')='completed'
            ), latest_change AS (
                SELECT sequence, json_extract(payload,'$.result.operationId') AS operation_id FROM receipts
                WHERE name IN ({{mutationFilter}})
                  AND json_extract(payload,'$.result.visualCheck.required')=1
                  AND coalesce(json_extract(payload,'$.result.deduplicated'),0)=0
                  AND length(json_extract(payload,'$.result.operationId'))>0
                ORDER BY sequence DESC LIMIT 1
            )
            SELECT (
                -- Either the model reported its finding (status), or the capture after the change
                -- carries the finding the gateway produced itself (review). The newer one counts.
                SELECT CASE WHEN name=$status THEN json_extract(payload,'$.result.visionReview.verdict')
                            ELSE json_extract(payload,'$.result.review.verdict') END FROM receipts
                WHERE sequence>latest_change.sequence
                  AND ((name=$status AND json_extract(payload,'$.result.visionReview.matchesCapture')=1
                        AND json_extract(payload,'$.result.visionReview.operationId')=latest_change.operation_id)
                    OR (name=$capture AND json_extract(payload,'$.result.review.verdict') IS NOT NULL))
                ORDER BY sequence DESC LIMIT 1
            ), (
                SELECT count(DISTINCT json_extract(payload,'$.result.visionReview.operationId')) FROM receipts
                WHERE name=$status AND json_extract(payload,'$.result.visionReview.matchesCapture')=1
                  AND json_extract(payload,'$.result.visionReview.verdict')='deviation'
            ) + (
                SELECT count(*) FROM receipts
                WHERE name=$capture AND json_extract(payload,'$.result.review.verdict') IN ('deviation','unclear')
            ) FROM latest_change;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$status", statusTool);
        command.Parameters.AddWithValue("$capture", captureTool);
        for (var index = 0; index < mutationTools.Length; index++)
            command.Parameters.AddWithValue($"$mutation{index}", mutationTools[index]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var verdict = reader.IsDBNull(0) ? null : reader.GetString(0);
        return verdict switch
        {
            "verified" or "unavailable" or "seen" => null,
            "deviation" or "unclear" when reader.GetInt64(1) >= 3 => null,
            "unclear" => $"Die letzte Sichtprüfung konnte nicht entscheiden. Nimm mit {captureTool} andere Blickwinkel oder das betroffene Objekt näher auf und nenne in expect, was zu sehen sein soll.",
            "deviation" => $"Die letzte Sichtprüfung meldet eine Abweichung. Arbeite den konkreten Befund mit {editTool} nach, speichere und prüfe anschließend eine neue Aufnahme. Beende den Auftrag erst mit dem tatsächlichen Prüfergebnis.",
            _ when captureTool == "unreal.view.capture" => $"Für die letzte Änderung fehlt noch der Sichtbefund. Nimm sie mit {captureTool} auf (expect nennt, was zu sehen sein soll); der Befund steht im Ergebnis. Fehlt er dort, lade imagePath mit image.input, prüfe mit media.analyze und melde den Befund über {statusTool} visionReview.",
            _ => $"Für die letzte Änderung fehlt noch der passende Sichtbefund. Nimm {captureTool}, lade das Bild mit image.input, prüfe genau diesen Upload mit media.analyze und melde operationId, SHA-256 und Befund über {statusTool} visionReview. Vergleiche vorhandene Bildvorlagen mit referenceUploadIds. Bei einem konkreten technischen Fehler melde unavailable.",
        };
    }
}

namespace Streaik.Tools;

public static partial class McpFormWire
{
    /// <summary>Writes ordinary native function/tool-use results and their normal streaming lifecycle.</summary>
    public static async Task WriteNativeAsync(Protocol protocol, string model, bool stream, IReadOnlyList<Call> calls,
        Func<object, Task> json, Func<object, string?, Task> frame, Func<Task> done)
    {
        Task Frame(object data, string? type = null) => frame(data, type);
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var name = McpFormContinuation.InputToolName;
        var id = (protocol switch { Protocol.Chat => "chatcmpl_", Protocol.Messages => "msg_", _ => "resp_" }) + Guid.NewGuid().ToString("N");

        Task Event(string type, object data) => Frame(data, type);

        switch (protocol)
        {
            case Protocol.Chat:
            {
                var tools = calls.Select(part => new { id = part.Id, type = "function", function = new { name, arguments = part.Input.GetRawText() }, provider_metadata = part.Metadata }).ToArray();
                if (!stream)
                {
                    await json(new { id, @object = "chat.completion", created, model, choices = new[] { new { index = 0,
                        message = new { role = "assistant", tool_calls = tools }, finish_reason = "tool_calls" } } });
                    return;
                }
                Task Chunk(object delta, string? finish_reason = null) => Frame(new { id, @object = "chat.completion.chunk", created, model,
                    choices = new[] { new { index = 0, delta, finish_reason } } });
                await Chunk(new { role = "assistant" });
                await Chunk(new { tool_calls = tools.Select((tool, index) => new { index, tool.id, tool.type, tool.function, tool.provider_metadata }).ToArray() });
                await Chunk(new { }, "tool_calls");
                await done();
                break;
            }
            case Protocol.Messages:
            {
                var tools = calls.Select(part => new { type = "tool_use", id = part.Id, name, input = part.Input, provider_metadata = part.Metadata }).ToArray();
                var usage = new { input_tokens = 0, output_tokens = 0 };
                object Message(bool start) => new { type = "message", id, model, role = "assistant", content = start ? [] : tools,
                    stop_reason = start ? null : "tool_use", stop_sequence = (string?)null, usage };
                if (!stream) { await json(Message(false)); return; }
                await Event("message_start", new { type = "message_start", message = Message(true) });
                for (var index = 0; index < tools.Length; index++)
                {
                    var tool = tools[index];
                    await Event("content_block_start", new { type = "content_block_start", index,
                        content_block = new { tool.type, tool.id, tool.name, input = new { }, tool.provider_metadata } });
                    await Event("content_block_delta", new { type = "content_block_delta", index,
                        delta = new { type = "input_json_delta", partial_json = tool.input.GetRawText() } });
                    await Event("content_block_stop", new { type = "content_block_stop", index });
                }
                await Event("message_delta", new { type = "message_delta", delta = new { stop_reason = "tool_use", stop_sequence = (string?)null }, usage });
                await Event("message_stop", new { type = "message_stop" });
                break;
            }
            case Protocol.Responses:
            {
                var tools = calls.Select(part => new { type = "function_call", id = "fc_" + part.Id[5..], call_id = part.Id, name,
                    arguments = part.Input.GetRawText(), status = "completed", provider_metadata = part.Metadata }).ToArray();
                object Response(bool start) => new { id, @object = "response", created_at = created, model,
                    status = start ? "in_progress" : "completed", output = start ? [] : tools };
                if (!stream) { await json(Response(false)); return; }
                var sequence = 0;
                await Event("response.created", new { type = "response.created", sequence_number = sequence++, response = Response(true) });
                await Event("response.in_progress", new { type = "response.in_progress", sequence_number = sequence++, response = Response(true) });
                for (var index = 0; index < tools.Length; index++)
                {
                    var tool = tools[index];
                    await Event("response.output_item.added", new { type = "response.output_item.added", sequence_number = sequence++, output_index = index,
                        item = new { tool.type, tool.id, tool.call_id, tool.name, arguments = "", status = "in_progress", tool.provider_metadata } });
                    await Event("response.function_call_arguments.delta", new { type = "response.function_call_arguments.delta",
                        sequence_number = sequence++, output_index = index, item_id = tool.id, delta = tool.arguments });
                    await Event("response.function_call_arguments.done", new { type = "response.function_call_arguments.done",
                        sequence_number = sequence++, output_index = index, item_id = tool.id, tool.name, tool.arguments });
                    await Event("response.output_item.done", new { type = "response.output_item.done", sequence_number = sequence++, output_index = index, item = tool });
                }
                await Event("response.completed", new { type = "response.completed", sequence_number = sequence, response = Response(false) });
                break;
            }
        }
    }
}

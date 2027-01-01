namespace Apeiron.Core;

/// <summary>作者に見せる理由が付いた失敗。メッセージには端末のパスを入れない。</summary>
public sealed class RecordException(string message, Exception? inner = null)
    : Exception(message, inner);

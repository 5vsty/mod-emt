using FSDEV.MOD.Emt.Emt.Validation;

namespace FSDEV.MOD.Emt.Emt.Chat;

public static class ChatValidator
{
    /// <summary>Without spaces around it and with one kind of line break; the line breaks inside stay.</summary>
    public static string Normalize(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    /// <param name="text">The normalized text.</param>
    public static List<ValidationError> ValidateMessage(string text) => ErrorReportValidator.ValidateText(text, true, ChatConstants.Limits.MAX_MESSAGE_LENGTH, ChatConstants.Fields.TEXT);

    /// <summary>The field of an error is "Items[index].Text", so the page can show it at the right sentence.</summary>
    /// <param name="items">With normalized texts.</param>
    /// <param name="stored">The list so far. A sentence from the time of a higher length limit may stay as it is, otherwise it would block every change of the list.</param>
    public static List<ValidationError> ValidateQuickMessages(IReadOnlyList<QuickMessage> items, IReadOnlyList<QuickMessage> stored)
    {
        var errors = new List<ValidationError>();
        if (items.Count > ChatConstants.Limits.MAX_QUICK_MESSAGES)
        {
            errors.Add(new(ChatConstants.Fields.ITEMS, ChatConstants.ValidationKeys.TOO_MANY));
        }

        if (items.Select(item => item.Id).Distinct().Count() != items.Count)
        {
            errors.Add(new(ChatConstants.Fields.ITEMS, ValidationKeys.INVALID));
        }

        var texts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var field = $"{ChatConstants.Fields.ITEMS}[{i}].{ChatConstants.Fields.TEXT}";
            var maxLength = stored.Contains(item) ? int.MaxValue : ChatConstants.Limits.MAX_QUICK_MESSAGE_LENGTH;
            var textErrors = ErrorReportValidator.ValidateText(item.Text, true, maxLength, field);
            errors.AddRange(textErrors);

            if (!texts.Add(item.Text) && textErrors.Count == 0)
            {
                errors.Add(new(field, ChatConstants.ValidationKeys.DUPLICATE));
            }
        }

        return errors;
    }
}

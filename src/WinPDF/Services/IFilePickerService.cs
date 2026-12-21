namespace WinPDF.Services;

/// <summary>
/// Service abstraction for opening and saving PDF document files via system pickers.
/// </summary>
public interface IFilePickerService
{
    /// <summary>
    /// Prompts the user to select an existing PDF file to open.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The path to the selected file, or <c>null</c> if the user cancelled.</returns>
    Task<string?> PickOpenPdfAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user to select one or more existing PDF files to open.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The list of selected file paths, or an empty list if cancelled.</returns>
    Task<IReadOnlyList<string>> PickOpenPdfsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user to select a destination path for saving a copy of the PDF.
    /// </summary>
    /// <param name="suggestedFileName">Initial file name suggestion.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The path chosen by the user, or <c>null</c> if cancelled.</returns>
    Task<string?> PickSavePdfAsync(string suggestedFileName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user to select an image file to insert onto the document.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The path to the selected image file, or <c>null</c> if cancelled.</returns>
    Task<string?> PickOpenImageAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompts the user to select a destination <c>.txt</c> path for exporting a plain-text file (such as a diagnostic bug report).
    /// </summary>
    /// <param name="suggestedFileName">Initial file name suggestion.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>The path chosen by the user, or <c>null</c> if cancelled.</returns>
    Task<string?> PickSaveTextAsync(string suggestedFileName, CancellationToken cancellationToken = default);
}

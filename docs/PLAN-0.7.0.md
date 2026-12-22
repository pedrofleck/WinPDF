# Plano de Implementação — WinPDF v0.7.0-alpha (Abas, Lado a Lado e Hibernação)

> **Status:** Fase 4 concluída (`0.7.0-alpha` na branch `dev/0.7.0`); próxima etapa: Fase 5 (Abrir Lado a Lado).

---

## 1. Arquitetura de Threads e Memória

- **NÃO há threads separadas por aba.** O PDFium (`pdfium.dll`) não é *thread-safe*, e o WinPDF já possui 1 única thread dedicada (`WinPDF.Pdfium` em `PdfiumService`) + 1 UI thread (STA WinUI 3) + thread pool para upload de `CanvasBitmap`.
- `PdfiumEngine` já gerencia múltiplos documentos simultaneamente por `documentId` (`_documents`, `_pageCache`), e o `TileCache` (32 MB) já chaveia bitmaps por `TileKey(DocumentId, PageIndex, ...)`.
- Uma única UI thread + uma única thread PDFium mantém **0.0% CPU ocioso** mesmo com várias abas abertas e evita desperdício de 8 MB de stack nativo por aba.

---

## 2. Fases de Implementação

### Fase 1 — Fundação Multi-Documento e Desacoplamento de Singletons *(Concluída)*
1. **Escopo por Janela (`WindowSession` + `WindowManager`):**
   - Manter globais como `Singleton`: `IPdfService`, `TileCache`, `ISettingsService`, `ISignatureStoreService`, `IDiagnosticLogService`, `WindowManager`.
   - Instanciar por janela (`WindowSession`): `WindowContext`, `FilePickerService`, `DialogService`, `ShellViewModel`, `SettingsViewModel`.
2. **Desestaticização do `PdfPageCanvas` via `PdfCanvasHost`:**
   - Substituir eventos estáticos e propriedades estáticas (`IsTouchScrubberDragging`, `IsSingleTouchViewerManipulating`) por um `PdfCanvasHost` anexado à árvore visual de cada `DocumentView`.
   - Eliminar `App.CurrentApp.Services.GetService<ShellViewModel>()` dentro de `PdfPageCanvas` e views, permitindo múltiplas janelas e dois painéis lado a lado sem interferência.
3. **Modelo de Estado Multi-Aba (`DocumentTabItem`, `TabHibernationSnapshot`, `ShellViewModel`):**
   - `ObservableCollection<DocumentTabItem> Tabs`, `SelectedTab`, `HasMultipleTabs`, histórico LIFO de abas fechadas (`_closedTabsHistory` para reabrir a última aba fechada).
   - Remover `oldValue.Dispose()` de `OnCurrentDocumentChanged` (o `Dispose` passa a ocorrer apenas ao fechar ou hibernar a aba).
   - Restaurar scroll (`LastHorizontalOffset`, `LastVerticalOffset`), zoom, modo de visualização, pesquisa e aba da sidebar ao alternar entre abas já abertas.

### Fase 2 — Barra de Abas Nativa (`TabView`) e Atalhos *(Concluída)*
1. **`TabView` nativo do WinUI 3 integrado ao Mica:**
   - **Visível apenas quando houver mais de 1 aba (`Tabs.Count > 1`).** Com 0 ou 1 documento aberto, a barra única de 48 DIPs permanece inalterada.
   - **Abas com largura igual (`TabWidthMode="Equal"`):** diminuem uniformemente conforme o número de abas cresce até um limite mínimo antes de rolar.
   - Indicador de modificação (`•`), indicador sutil de aba hibernada, fechar com clique do meio, reordenação por drag-and-drop, `TabDroppedOutside` (arrastar aba para fora criando nova janela mantendo edições não salvas) e menu de contexto na aba (*Fechar*, *Fechar outras*, *Mover para nova janela*, *Abrir lado a lado*, *Duplicar aba*).
2. **Atalhos e proteção:**
   - `Ctrl+T` (nova aba), `Ctrl+W` / `Ctrl+F4` (fechar aba), `Ctrl+Tab` / `Ctrl+Shift+Tab` (alternar abas), `Ctrl+1..9`, `Ctrl+Shift+T` (reabrir última aba fechada).
   - Deduplicação ao abrir PDF já aberto na mesma janela (foca a aba existente).
   - Ao fechar janela com múltiplas abas modificadas, confirmar cada aba suja (`ConfirmAllUnsavedTabsAsync`).

### Fase 3 — Preferência de Abertura, `SplitButton` Extensível, Restauração de Abas e Single-Instance *(Concluída)*
1. **Configuração de abertura (`AppSettings.DefaultOpenBehavior`):**
   - Enum `DocumentOpenTarget { NewTab, NewWindow }` com padrão **`NewTab`** (invertível para `NewWindow` nas Configurações → Geral).
2. **Botão "Abrir arquivo" como `SplitButton` Fluent 2:**
   - Clique principal executa o modo primário configurado (**Abrir em nova aba** por padrão, ou **Abrir em nova janela** se invertido).
   - Seta dropdown (`▾`) ao lado do botão inclui:
     - Ação secundária de abertura (*Abrir em nova janela* / *Abrir em nova aba*, invertida automaticamente conforme a configuração);
     - **Abrir lado a lado…** (placeholder com aviso não intrusivo até a Fase 5);
     - **Reabrir aba fechada** (`Ctrl+Shift+T`);
     - Separador + espaço reservado para a **lista de documentos recentes** (integrada na Fase 4).
3. **Reabrir último(s) documento(s) com múltiplas abas (`LastOpenedTabs` / `LastOpenedTabIndex`):**
   - Opção renomeada para incluir plural (*"Reabrir último(s) documento(s) ao iniciar"*), restaurando todas as abas abertas e a aba ativa da sessão anterior.
4. **Single-Instance (`Program.cs`):**
   - Ativação via `AppInstance.FindOrRegisterForKey("WinPDF.Main")` (unpackaged e MSIX), redirecionando arquivos abertos pelo Explorer para nova aba na janela ativa ou nova janela conforme configuração e `--new-window`.

### Fase 4 — Tela Inicial com Documentos Recentes *(Concluída)*
- Tela inicial (`HomeView.xaml(.cs)`) em grade responsiva sobre Mica (sem barra lateral e sem barra de abas), exibida ao iniciar sem documento, ao fechar a última aba, ou via `Ctrl+T` / botão `+` da barra de abas (com botão `×` / `Esc` para voltar quando há abas abertas).
- Cartões exibem miniatura da última página aberta (`RecentThumbnailCacheService` — cache JPEG em disco em `%LOCALAPPDATA%\WinPDF\thumbcache\`, sem baixar placeholders da nuvem e com **0 MB** de RAM ociosa), título em negrito e localização com ícone contextual de nuvem/rede (`OneDrive`, `Google Drive`, `Dropbox`, `iCloud Drive`, UNC/rede).
- Configuração **Mostrar documentos recentes** (`AppSettings.ShowRecentFiles`) em Configurações e lista dos últimos 10 recentes no dropdown do `SplitButton` **Abrir arquivo** (oculta quando desativada).

### Fase 5 — Abrir Lado a Lado (Opção A: Split View Interno)
- Split View interno dentro da mesma janela (`PrimaryDocumentView` | `SplitterContainer` redimensionável | `SecondaryDocumentView`).
- Borda sutil na cor de destaque indica o painel ativo (`ActivePane`), roteando comandos da barra superior, sidebar, pesquisa, atalhos e `Ctrl+S` para o painel em foco.
- Suporte completo em Tela Cheia (`F11`) e comparação de dois PDFs diferentes ou duas páginas do mesmo PDF.

### Fase 6 — Hibernação Automática de Abas Inativas (Economia de RAM)
- **Estratégia híbrida (sem escrita desnecessária em SSD):**
  - Abas **limpas** (`HasUnsavedChanges == false`) em background além de `MaxWarmTabs` (3–4) ou ociosas há 5 minutos fecham `FPDF_DOCUMENT`, limpam `TileCache`/miniaturas e mantêm apenas `TabHibernationSnapshot` (~2 KB). Economia típica de **20–120 MB** por PDF pesado, com reabertura transparente em ~20–80 ms.
  - Abas **com alterações não salvas** (`HasUnsavedChanges == true`) são protegidas contra hibernação automática para preservar edições e a pilha de Undo/Redo.
- O timer de inatividade só roda enquanto houver abas elegíveis em background (**0.0% CPU ocioso**).

### Fase 7 — Verificação e Benchmarks
- Build x64/ARM64 sem avisos, `tools/Check-Resources.ps1` para paridade `en-US` / `pt-BR`.
- Extensão do `AutoTestRunner` / `RamBenchmarkRunner` cobrindo múltiplas abas, hibernação, side-by-side e zero vazamento de handles nativos.

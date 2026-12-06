using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit;
using KamiToolKit.Classes;
using KamiToolKit.Extensions;
using KamiToolKit.Nodes;

namespace WondrousTailsSolver;

public unsafe class AddonWeeklyBingoController : AddonController<AddonWeeklyBingo> {
    private const uint DescriptionNodeId = 34;
    private const int CellCount = 16;

    // ReadBoard results that are not a board mask (masks are 0..0xFFFF).
    private const int BoardFunctionMissing = -2;
    private const int BoardCountMismatch = -3;

    // Never returned by ReadBoard, so the first comparison after a reset always rebuilds.
    private const int NoBoardShown = -1;

    private TextNode? probabilityTextNode;
    private int shownBoard = NoBoardShown;
    private byte[]? descriptionTextAfterTrim;
    private ushort? originalDescriptionHeight;
    private bool descriptionNodeMissingLogged;
    private bool stickerFunctionMissingLogged;
    private bool countMismatchLoggedThisOpen;
    private bool descriptionLayoutLoggedThisOpen;

    public AddonWeeklyBingoController(IDalamudPluginInterface pluginInterface) : base(pluginInterface) {
        OnAttach += AttachNodes;
        OnRefresh += AddonRefresh;
        OnUpdate += AddonRefresh;
        OnDetach += DetachNodes;
        Enable();
    }

    private void AttachNodes(AddonWeeklyBingo* addon) {
        countMismatchLoggedThisOpen = false;
        descriptionLayoutLoggedThisOpen = false;
        descriptionTextAfterTrim = null;

        var existingTextNode = addon->GetTextNodeById(DescriptionNodeId);
        if (existingTextNode is null) {
            LogDescriptionNodeMissing();
            return;
        }
        
        // Shrink existing node, the game doesn't need that space anyway. The original height is
        // kept so detaching restores it exactly (scaling back by 3/2 loses a pixel to rounding).
        var originalHeight = existingTextNode->GetHeight();
        originalDescriptionHeight = originalHeight;
        existingTextNode->SetHeight((ushort)(originalHeight * 2.0f / 3.0f));

        // Read the board now: the first PostUpdate only rebuilds the text when the board changed.
        shownBoard = ReadBoard();

        // Add new custom text node to ui
        probabilityTextNode = new TextNode {
            NodeFlags = NodeFlags.Enabled | NodeFlags.Visible,
            Size = new Vector2(existingTextNode->GetWidth(), existingTextNode->GetHeight()),
            Position = new Vector2(existingTextNode->GetXFloat(), existingTextNode->GetYFloat() + existingTextNode->GetHeight()),
            TextColor = existingTextNode->TextColor.ToVector4(),
            TextOutlineColor = existingTextNode->EdgeColor.ToVector4(),
            BackgroundColor = existingTextNode->BackgroundColor.ToVector4(),
            FontSize = existingTextNode->FontSize,
            LineSpacing = existingTextNode->LineSpacing,
            CharSpacing = existingTextNode->CharSpacing,
            TextFlags = TextFlags.MultiLine | (TextFlags)existingTextNode->TextFlags,
            Text = BuildProbabilityText(shownBoard),
        };

        System.NativeController.AttachNode(probabilityTextNode, (AtkResNode*)existingTextNode, NodePosition.AfterTarget);
    }
    
    /// <remarks>
    /// Runs every frame while the journal is open, so the common path only compares: the
    /// description is reparsed only when its bytes differ from what the last trim left behind
    /// (the game may rewrite it at any time), and the chances text is rebuilt only when the
    /// board changed.
    /// </remarks>
    private void AddonRefresh(AddonWeeklyBingo* addon) {
        if (probabilityTextNode is null) return;

        var existingTextNode = addon->GetTextNodeById(DescriptionNodeId);
        if (existingTextNode is null) {
            LogDescriptionNodeMissing();
            return;
        }

        if (descriptionTextAfterTrim is null || !existingTextNode->NodeText.AsSpan().SequenceEqual(descriptionTextAfterTrim))
            TrimDescription(existingTextNode);

        var board = ReadBoard();
        if (board == shownBoard) return;

        shownBoard = board;
        probabilityTextNode.Text = BuildProbabilityText(board);
    }

    private void TrimDescription(AtkTextNode* existingTextNode) {
        var nodeText = SeString.Parse(existingTextNode->NodeText);

        var lineBreakIndex = -1;
        for (var index = 0; index < nodeText.Payloads.Count; index++)
        {
            if (index > 0)
            {
                var previousPayload = nodeText.Payloads[index - 1];
                var payload = nodeText.Payloads[index];

                if (previousPayload.Type is PayloadType.NewLine && payload.Type is PayloadType.NewLine)
                {
                    lineBreakIndex = index - 1;
                    break;
                }
            }
        }

        // Shape only, never the text: tells whether the double-newline cut works on this client.
        if (!descriptionLayoutLoggedThisOpen && nodeText.Payloads.Count > 0) {
            descriptionLayoutLoggedThisOpen = true;
            var newLines = nodeText.Payloads.Count(p => p.Type is PayloadType.NewLine);
            System.Log.Information($"天書說明文字：payload {nodeText.Payloads.Count} 個、換行 {newLines} 個、"
                + (lineBreakIndex is -1 ? "沒有連續兩個換行（不剪字，可能與機率列重疊）。" : "有連續兩個換行（已剪字）。"));
        }

        if (lineBreakIndex is not -1)
        {
            var newString = new SeStringBuilder();

            for (var index = 0; index < lineBreakIndex; index++)
            {
                newString.Add(nodeText.Payloads[index]);
            }
            // The native SetText reads up to a 0 byte; Encode() has none.
            existingTextNode->SetText(newString.Build().EncodeWithNullTerminator());
        }

        descriptionTextAfterTrim = existingTextNode->NodeText.AsSpan().ToArray();
    }

    /// <summary>
    /// Board mask (bit i = cell i), or <see cref="BoardFunctionMissing"/> /
    /// <see cref="BoardCountMismatch"/> when the board cannot be trusted.
    /// </summary>
    /// <remarks>
    /// Self-check: the per-cell reads must add up to the game's own sticker count. CS documents
    /// the cell index as 1-based while this plugin passes 0..15; a mismatch means the base is
    /// not what we assume, so no chances are shown rather than wrong ones.
    /// </remarks>
    private int ReadBoard() {
        // Calling an unresolved member function throws; check the pointer instead.
        if (PlayerState.MemberFunctionPointers.IsWeeklyBingoStickerPlaced == null) {
            if (!stickerFunctionMissingLogged) {
                stickerFunctionMissingLogged = true;
                System.Log.Warning("讀不到天書印花狀態（IsWeeklyBingoStickerPlaced 解不出位址，可能是遊戲改版），機率不顯示。");
            }

            return BoardFunctionMissing;
        }

        var playerState = PlayerState.Instance();
        var mask = 0;
        for (var index = 0; index < CellCount; index++) {
            if (playerState->IsWeeklyBingoStickerPlaced(index))
                mask |= 1 << index;
        }

        var counted = BitOperations.PopCount((uint)mask);
        var placed = playerState->WeeklyBingoNumPlacedStickers;
        if (counted != placed) {
            if (!countMismatchLoggedThisOpen) {
                countMismatchLoggedThisOpen = true;
                System.Log.Information($"天書印花數對不上：逐格讀到 mask=0x{mask:X4}（{counted} 個），遊戲自己說 {placed} 個；格子編號基準可能已改變，機率不顯示。");
            }

            return BoardCountMismatch;
        }

        return mask;
    }

    private static SeString BuildProbabilityText(int board) {
        var notice = board switch {
            BoardFunctionMissing => "Sticker status unavailable (game update)".Loc(),
            BoardCountMismatch => "Sticker count mismatch, chances hidden".Loc(),
            _ => null,
        };

        if (notice is null)
            return System.PerfectTails.GetProbabilitySeString(board, BitOperations.PopCount((uint)board));

        return new SeStringBuilder()
            .AddText("Line Chances:".Loc() + " ")
            .AddUiForeground(notice, 704)
            .Build();
    }

    private void LogDescriptionNodeMissing() {
        if (descriptionNodeMissingLogged) return;
        descriptionNodeMissingLogged = true;
        System.Log.Warning($"找不到天書說明節點（節點 {DescriptionNodeId}），機率不顯示。");
    }
    
    private void DetachNodes(AddonWeeklyBingo* addon) {
        var existingTextNode = addon->GetTextNodeById(DescriptionNodeId);
        if (existingTextNode is not null && originalDescriptionHeight is { } originalHeight) {
            existingTextNode->SetHeight(originalHeight);
        }

        originalDescriptionHeight = null;
        shownBoard = NoBoardShown;
        descriptionTextAfterTrim = null;

        System.NativeController.DetachNode(probabilityTextNode, () => {
            probabilityTextNode?.Dispose();
            probabilityTextNode = null;
        });
    }
}
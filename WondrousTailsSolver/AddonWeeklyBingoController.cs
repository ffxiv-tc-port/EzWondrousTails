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

    private TextNode? probabilityTextNode;
    private bool descriptionNodeMissingLogged;
    private bool stickerFunctionMissingLogged;
    private bool countMismatchLoggedThisOpen;

    public AddonWeeklyBingoController(IDalamudPluginInterface pluginInterface) : base(pluginInterface) {
        OnAttach += AttachNodes;
        OnRefresh += AddonRefresh;
        OnUpdate += AddonRefresh;
        OnDetach += DetachNodes;
        Enable();
    }

    private void AttachNodes(AddonWeeklyBingo* addon) {
        countMismatchLoggedThisOpen = false;

        var existingTextNode = addon->GetTextNodeById(DescriptionNodeId);
        if (existingTextNode is null) {
            LogDescriptionNodeMissing();
            return;
        }
        
        // Shrink existing node, the game doesn't need that space anyway.
        existingTextNode->SetHeight((ushort)(existingTextNode->GetHeight() * 2.0f / 3.0f));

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
            Text = BuildProbabilityText(ReadBoard()),
        };

        System.NativeController.AttachNode(probabilityTextNode, (AtkResNode*)existingTextNode, NodePosition.AfterTarget);
    }
    
    private void AddonRefresh(AddonWeeklyBingo* addon) {
        if (probabilityTextNode is not null) {
            var existingTextNode = addon->GetTextNodeById(DescriptionNodeId);
            if (existingTextNode is null) {
                LogDescriptionNodeMissing();
                return;
            }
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

            probabilityTextNode.Text = BuildProbabilityText(ReadBoard());
        }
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
        var existingTextNode = addon->GetTextNodeById(34);
        if (existingTextNode is not null) {
            existingTextNode->SetHeight((ushort)(existingTextNode->GetHeight() * 3.0f / 2.0f));
        }

        System.NativeController.DetachNode(probabilityTextNode, () => {
            probabilityTextNode?.Dispose();
            probabilityTextNode = null;
        });
    }
}
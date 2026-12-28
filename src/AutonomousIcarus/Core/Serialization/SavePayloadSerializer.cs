using System;
using System.Collections.Generic;
using System.IO;
using AutonomousIcarus.Core.Models;

namespace AutonomousIcarus.Core.Serialization
{
    public static class SavePayloadSerializer
    {
        private const uint MagicHeader = 0x41494352; // "AICR"
        private const int MaxCollectionEntries = 100000;
        private const int MaxBlobBytes = 16 * 1024 * 1024;

        public static void Write(BinaryWriter writer, SavePayload payload)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (payload == null) throw new ArgumentNullException(nameof(payload));

            writer.Write(MagicHeader);
            writer.Write(SavePayload.CurrentSchemaVersion);
            writer.Write(payload.SelectedSourceHubPlanetId);

            var orders = payload.Orders ?? new List<RemoteBuildOrder>();
            writer.Write(orders.Count);
            for (int i = 0; i < orders.Count; i++)
            {
                WriteOrder(writer, orders[i]);
            }

            var escrow = payload.EscrowBuffer ?? new List<EscrowEntry>();
            writer.Write(escrow.Count);
            for (int i = 0; i < escrow.Count; i++)
            {
                var entry = escrow[i];
                writer.Write(entry.ItemId);
                writer.Write(entry.Count);
                writer.Write(entry.LastUpdatedTick);
            }

            var footprints = payload.ActiveFootprints ?? new List<ReservedFootprint>();
            writer.Write(footprints.Count);
            for (int i = 0; i < footprints.Count; i++)
            {
                WriteFootprint(writer, footprints[i]);
            }
        }

        public static SavePayload Read(BinaryReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));

            uint magic = reader.ReadUInt32();
            if (magic != MagicHeader)
            {
                throw new InvalidDataException($"Invalid AutonomousIcarus save header: 0x{magic:X8}");
            }

            int schemaVersion = reader.ReadInt32();
            if (schemaVersion != SavePayload.CurrentSchemaVersion)
            {
                throw new InvalidDataException($"Unsupported AutonomousIcarus save schema version: {schemaVersion}");
            }

            var payload = new SavePayload
            {
                SchemaVersion = schemaVersion,
                SelectedSourceHubPlanetId = reader.ReadInt32()
            };

            int orderCount = ReadBoundedCount(reader, "orders");
            for (int i = 0; i < orderCount; i++)
            {
                payload.Orders.Add(ReadOrder(reader));
            }

            int escrowCount = ReadBoundedCount(reader, "escrow");
            for (int i = 0; i < escrowCount; i++)
            {
                payload.EscrowBuffer.Add(new EscrowEntry
                {
                    ItemId = reader.ReadInt32(),
                    Count = reader.ReadInt32(),
                    LastUpdatedTick = reader.ReadInt64()
                });
            }

            int footprintCount = ReadBoundedCount(reader, "footprints");
            for (int i = 0; i < footprintCount; i++)
            {
                payload.ActiveFootprints.Add(ReadFootprint(reader));
            }

            return payload;
        }

        private static void WriteOrder(BinaryWriter w, RemoteBuildOrder order)
        {
            w.Write(order.OrderId.ToByteArray());
            w.Write(order.CreatedTick);
            w.Write((byte)order.Status);
            w.Write((byte)order.Kind);
            w.Write(order.SourceHubPlanetId);
            w.Write(order.TargetPlanetId);
            w.Write(order.SelectedVeinType);
            WriteSnapshot(w, order.Snapshot ?? new TemplateSnapshot());

            bool hasFootprint = order.ReservedFootprint != null;
            w.Write(hasFootprint);
            if (hasFootprint)
            {
                WriteFootprint(w, order.ReservedFootprint);
            }

            WriteMaterialList(w, order.DeductedItems);
            w.Write(order.DeductedNetSandDelta);
            w.Write(order.DispatchTick);
            w.Write(order.ArrivalTick);
            w.Write(order.FailureReason ?? string.Empty);
        }

        private static RemoteBuildOrder ReadOrder(BinaryReader r)
        {
            byte[] guidBytes = r.ReadBytes(16);
            if (guidBytes.Length != 16)
            {
                throw new EndOfStreamException("Truncated OrderId GUID in save payload.");
            }

            var order = new RemoteBuildOrder
            {
                OrderId = new Guid(guidBytes),
                CreatedTick = r.ReadInt64(),
                Status = (OrderStatus)r.ReadByte(),
                Kind = (OrderKind)r.ReadByte(),
                SourceHubPlanetId = r.ReadInt32(),
                TargetPlanetId = r.ReadInt32(),
                SelectedVeinType = r.ReadInt32(),
                Snapshot = ReadSnapshot(r)
            };

            bool hasFootprint = r.ReadBoolean();
            if (hasFootprint)
            {
                order.ReservedFootprint = ReadFootprint(r);
            }

            order.DeductedItems = ReadMaterialList(r);
            order.DeductedNetSandDelta = r.ReadInt64();
            order.DispatchTick = r.ReadInt64();
            order.ArrivalTick = r.ReadInt64();
            order.FailureReason = r.ReadString();
            return order;
        }

        private static void WriteSnapshot(BinaryWriter w, TemplateSnapshot snap)
        {
            w.Write(snap.RelativePath ?? string.Empty);
            w.Write(snap.DisplayName ?? string.Empty);
            w.Write(snap.Sha256Hex ?? string.Empty);
            byte[] blob = snap.CompressedBase64Payload ?? Array.Empty<byte>();
            w.Write(blob.Length);
            if (blob.Length > 0)
            {
                w.Write(blob);
            }

            w.Write(snap.BuildingCount);
            w.Write(snap.AreaWidth);
            w.Write(snap.AreaHeight);
            w.Write(snap.ContainsMk1Miner);
            WriteMaterialList(w, snap.BuildingRequirements);
        }

        private static TemplateSnapshot ReadSnapshot(BinaryReader r)
        {
            var snap = new TemplateSnapshot
            {
                RelativePath = r.ReadString(),
                DisplayName = r.ReadString(),
                Sha256Hex = r.ReadString()
            };

            int blobLen = r.ReadInt32();
            if (blobLen < 0 || blobLen > MaxBlobBytes)
            {
                throw new InvalidDataException($"Invalid snapshot payload length: {blobLen}");
            }

            snap.CompressedBase64Payload = blobLen > 0 ? r.ReadBytes(blobLen) : Array.Empty<byte>();
            if (snap.CompressedBase64Payload.Length != blobLen)
            {
                throw new EndOfStreamException("Truncated snapshot payload in save file.");
            }

            snap.BuildingCount = r.ReadInt32();
            snap.AreaWidth = r.ReadInt32();
            snap.AreaHeight = r.ReadInt32();
            snap.ContainsMk1Miner = r.ReadBoolean();
            snap.BuildingRequirements = ReadMaterialList(r);
            return snap;
        }

        private static void WriteFootprint(BinaryWriter w, ReservedFootprint fp)
        {
            w.Write(fp.OrderId.ToByteArray());
            w.Write(fp.TargetPlanetId);
            w.Write(fp.StartLongitudeRad);
            w.Write(fp.StartLatitudeRad);
            w.Write(fp.EndLongitudeRad);
            w.Write(fp.EndLatitudeRad);
            w.Write(fp.AnchorX);
            w.Write(fp.AnchorY);
            w.Write(fp.AnchorZ);
            w.Write(fp.AnchorYawDeg);
            w.Write(fp.TargetVeinGroupIndex);
        }

        private static ReservedFootprint ReadFootprint(BinaryReader r)
        {
            byte[] guidBytes = r.ReadBytes(16);
            if (guidBytes.Length != 16)
            {
                throw new EndOfStreamException("Truncated ReservedFootprint OrderId GUID.");
            }

            return new ReservedFootprint
            {
                OrderId = new Guid(guidBytes),
                TargetPlanetId = r.ReadInt32(),
                StartLongitudeRad = r.ReadSingle(),
                StartLatitudeRad = r.ReadSingle(),
                EndLongitudeRad = r.ReadSingle(),
                EndLatitudeRad = r.ReadSingle(),
                AnchorX = r.ReadSingle(),
                AnchorY = r.ReadSingle(),
                AnchorZ = r.ReadSingle(),
                AnchorYawDeg = r.ReadSingle(),
                TargetVeinGroupIndex = r.ReadInt32()
            };
        }

        private static void WriteMaterialList(BinaryWriter w, List<MaterialRequirement> list)
        {
            int count = list?.Count ?? 0;
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                w.Write(list[i].ItemId);
                w.Write(list[i].Count);
            }
        }

        private static List<MaterialRequirement> ReadMaterialList(BinaryReader r)
        {
            int count = ReadBoundedCount(r, "materials");
            var list = new List<MaterialRequirement>(count);
            for (int i = 0; i < count; i++)
            {
                list.Add(new MaterialRequirement(r.ReadInt32(), r.ReadInt32()));
            }

            return list;
        }

        private static int ReadBoundedCount(BinaryReader r, string fieldName)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > MaxCollectionEntries)
            {
                throw new InvalidDataException($"Out-of-bounds count ({count}) while reading {fieldName}.");
            }

            return count;
        }
    }
}

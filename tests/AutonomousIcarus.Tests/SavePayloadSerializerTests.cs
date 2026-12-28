using System;
using System.Collections.Generic;
using System.IO;
using AutonomousIcarus.Core.Models;
using AutonomousIcarus.Core.Serialization;
using AutonomousIcarus.Core.Services;
using Xunit;

namespace AutonomousIcarus.Tests
{
    public sealed class SavePayloadSerializerTests
    {
        [Fact]
        public void RoundTrip_PopulatedPayload_PreservesAllFieldsExactly()
        {
            Guid orderId = Guid.NewGuid();
            string bpString = "BLUEPRINT:0,10,0,0,0,0,0,0,638000000000000000,0.10.35.29659,Test,Desc\"AAAA\"BBBB";
            var fp = new ReservedFootprint
            {
                OrderId = orderId,
                TargetPlanetId = 102,
                StartLongitudeRad = 0.1f,
                StartLatitudeRad = -0.2f,
                EndLongitudeRad = 0.3f,
                EndLatitudeRad = 0.2f,
                AnchorX = 1.5f,
                AnchorY = 2.5f,
                AnchorZ = 3.5f,
                AnchorYawDeg = 90f,
                TargetVeinGroupIndex = 4
            };

            var original = new SavePayload
            {
                SelectedSourceHubPlanetId = 101,
                Orders = new List<RemoteBuildOrder>
                {
                    new RemoteBuildOrder
                    {
                        OrderId = orderId,
                        CreatedTick = 1000,
                        Status = OrderStatus.InTransit,
                        Kind = OrderKind.Mk1Mining,
                        SourceHubPlanetId = 101,
                        TargetPlanetId = 102,
                        SelectedVeinType = 1,
                        Snapshot = new TemplateSnapshot
                        {
                            RelativePath = "02_Mining/iron_mk1.txt",
                            DisplayName = "Iron Mk1",
                            Sha256Hex = SnapshotCodec.ComputeSha256Hex(bpString),
                            CompressedBase64Payload = SnapshotCodec.CompressUtf8(bpString),
                            BuildingCount = 12,
                            AreaWidth = 10,
                            AreaHeight = 8,
                            ContainsMk1Miner = true,
                            BuildingRequirements = new List<MaterialRequirement>
                            {
                                new MaterialRequirement(2301, 2),
                                new MaterialRequirement(2001, 10)
                            }
                        },
                        ReservedFootprint = fp,
                        DeductedItems = new List<MaterialRequirement>
                        {
                            new MaterialRequirement(1131, 40),
                            new MaterialRequirement(2301, 2)
                        },
                        DeductedNetSandDelta = 250,
                        DispatchTick = 1200,
                        ArrivalTick = 3000,
                        FailureReason = string.Empty
                    }
                },
                EscrowBuffer = new List<EscrowEntry>
                {
                    new EscrowEntry { ItemId = 2301, Count = 3, LastUpdatedTick = 2500 }
                },
                ActiveFootprints = new List<ReservedFootprint> { fp }
            };

            byte[] bytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                SavePayloadSerializer.Write(bw, original);
                bw.Flush();
                bytes = ms.ToArray();
            }

            SavePayload loaded;
            using (var ms = new MemoryStream(bytes))
            using (var br = new BinaryReader(ms))
            {
                loaded = SavePayloadSerializer.Read(br);
            }

            Assert.Equal(SavePayload.CurrentSchemaVersion, loaded.SchemaVersion);
            Assert.Equal(101, loaded.SelectedSourceHubPlanetId);
            Assert.Single(loaded.Orders);
            Assert.Equal(orderId, loaded.Orders[0].OrderId);
            Assert.Equal(OrderStatus.InTransit, loaded.Orders[0].Status);
            Assert.Equal(OrderKind.Mk1Mining, loaded.Orders[0].Kind);
            Assert.Equal(3000, loaded.Orders[0].ArrivalTick);
            Assert.Equal(250, loaded.Orders[0].DeductedNetSandDelta);
            Assert.Equal("02_Mining/iron_mk1.txt", loaded.Orders[0].Snapshot.RelativePath);
            Assert.True(SnapshotCodec.VerifySnapshotIntegrity(
                loaded.Orders[0].Snapshot.CompressedBase64Payload,
                loaded.Orders[0].Snapshot.Sha256Hex,
                out string decoded));
            Assert.Equal(bpString, decoded);
            Assert.NotNull(loaded.Orders[0].ReservedFootprint);
            Assert.Equal(4, loaded.Orders[0].ReservedFootprint.TargetVeinGroupIndex);
            Assert.Single(loaded.EscrowBuffer);
            Assert.Equal(2301, loaded.EscrowBuffer[0].ItemId);
            Assert.Equal(3, loaded.EscrowBuffer[0].Count);
            Assert.Single(loaded.ActiveFootprints);
        }

        [Fact]
        public void Read_InvalidMagicHeader_ThrowsInvalidDataException()
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(0xDEADBEEF);
                bw.Write(1);
            }

            ms.Position = 0;
            using var br = new BinaryReader(ms);
            Assert.Throws<InvalidDataException>(() => SavePayloadSerializer.Read(br));
        }

        [Fact]
        public void Read_UnsupportedSchemaVersion_ThrowsInvalidDataException()
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(0x41494352u); // "AICR"
                bw.Write(99);
            }

            ms.Position = 0;
            using var br = new BinaryReader(ms);
            Assert.Throws<InvalidDataException>(() => SavePayloadSerializer.Read(br));
        }
    }
}

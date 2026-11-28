using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SmartPalm.DeviceService.Infrastructure.Persistence;

#nullable disable

namespace SmartPalm.DeviceService.Infrastructure.Persistence.Migrations;

[DbContext(typeof(DeviceDbContext))]
[Migration("20261128000000_IngestionConnectivity")]
public partial class IngestionConnectivity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTime>(name: "last_ingested_at", schema: "device", table: "edge_gateways", type: "timestamp with time zone", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "last_ingested_at", schema: "device", table: "edge_gateways");
}

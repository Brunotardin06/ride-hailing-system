using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RideService.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxDestinations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessage_DispatchedAt",
                table: "OutboxMessage");

            migrationBuilder.AddColumn<string>(
                name: "Destination",
                table: "OutboxMessage",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "RabbitMQ");

            migrationBuilder.AddColumn<string>(
                name: "MessageKey",
                table: "OutboxMessage",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Topic",
                table: "OutboxMessage",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessage_Destination_DispatchedAt",
                table: "OutboxMessage",
                columns: new[] { "Destination", "DispatchedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_OutboxMessage_Destination_DispatchedAt",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "Destination",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "MessageKey",
                table: "OutboxMessage");

            migrationBuilder.DropColumn(
                name: "Topic",
                table: "OutboxMessage");

            migrationBuilder.CreateIndex(
                name: "IX_OutboxMessage_DispatchedAt",
                table: "OutboxMessage",
                column: "DispatchedAt");
        }
    }
}

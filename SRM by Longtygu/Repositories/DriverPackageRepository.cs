using SRM_by_Longtygu.Database;
using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SQLite;
using System.Globalization;

namespace SRM_by_Longtygu.Repositories
{
    public class DriverPackageRepository : IDriverPackageRepository
    {
        private readonly ILogService _logService;

        public DriverPackageRepository(ILogService logService)
        {
            _logService = logService;
        }

        public IEnumerable<DriverPackage> GetAll()
        {
            var list = new List<DriverPackage>();
            using (var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString()))
            {
                connection.Open();
                var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT * FROM DriverPackages";
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) list.Add(Map(reader));
                }
            }
            return list;
        }

        public DriverPackage FindBySha256(string sha256)
        {
            if (string.IsNullOrWhiteSpace(sha256)) return null;
            using (var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString()))
            {
                connection.Open();
                var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT * FROM DriverPackages WHERE lower(Sha256) = lower(@Sha) LIMIT 1";
                cmd.Parameters.AddWithValue("@Sha", sha256);
                using (var reader = cmd.ExecuteReader())
                {
                    return reader.Read() ? Map(reader) : null;
                }
            }
        }

        public int Add(DriverPackage package)
        {
            try
            {
                using (var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString()))
                {
                    connection.Open();
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = @"
                        INSERT INTO DriverPackages
                            (Name, DeviceClass, Manufacturer, Version, DriverDate, InfName, Architecture, HardwareIds, IsSigned, FileName, SizeBytes, Sha256, AddedDate, LastInstalledDate)
                        VALUES
                            (@Name, @DeviceClass, @Manufacturer, @Version, @DriverDate, @InfName, @Architecture, @HardwareIds, @IsSigned, @FileName, @SizeBytes, @Sha256, @AddedDate, NULL);
                        SELECT last_insert_rowid();";
                    cmd.Parameters.AddWithValue("@Name", package.Name);
                    cmd.Parameters.AddWithValue("@DeviceClass", package.DeviceClass);
                    cmd.Parameters.AddWithValue("@Manufacturer", package.Manufacturer);
                    cmd.Parameters.AddWithValue("@Version", package.Version);
                    cmd.Parameters.AddWithValue("@DriverDate", package.DriverDate);
                    cmd.Parameters.AddWithValue("@InfName", package.InfName);
                    cmd.Parameters.AddWithValue("@Architecture", package.Architecture);
                    cmd.Parameters.AddWithValue("@HardwareIds", package.HardwareIds);
                    cmd.Parameters.AddWithValue("@IsSigned", package.IsSigned ? 1 : 0);
                    cmd.Parameters.AddWithValue("@FileName", package.FileName);
                    cmd.Parameters.AddWithValue("@SizeBytes", package.SizeBytes);
                    cmd.Parameters.AddWithValue("@Sha256", package.Sha256);
                    cmd.Parameters.AddWithValue("@AddedDate", package.AddedDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    int id = Convert.ToInt32(cmd.ExecuteScalar());
                    _logService?.LogInfo($"Đã thêm gói driver vào kho: \"{package.Name}\" {package.Version} ({package.FileName})");
                    return id;
                }
            }
            catch (Exception ex)
            {
                _logService?.LogError($"Lỗi khi thêm gói driver \"{package.Name}\"", ex);
                throw;
            }
        }

        public void MarkInstalled(int id, DateTime when)
        {
            try
            {
                using (var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString()))
                {
                    connection.Open();
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "UPDATE DriverPackages SET LastInstalledDate=@When WHERE Id=@Id";
                    cmd.Parameters.AddWithValue("@When", when.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("@Id", id);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                _logService?.LogError($"Lỗi khi ghi ngày cài gói driver Id={id}", ex);
            }
        }

        public void Delete(int id)
        {
            try
            {
                using (var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString()))
                {
                    connection.Open();
                    var cmd = connection.CreateCommand();
                    cmd.CommandText = "DELETE FROM DriverPackages WHERE Id=@Id";
                    cmd.Parameters.AddWithValue("@Id", id);
                    cmd.ExecuteNonQuery();
                }
                _logService?.LogWarning($"Đã xóa gói driver khỏi kho Id={id}");
            }
            catch (Exception ex)
            {
                _logService?.LogError($"Lỗi khi xóa gói driver Id={id}", ex);
                throw;
            }
        }

        private static DriverPackage Map(IDataRecord r)
        {
            return new DriverPackage
            {
                Id = Convert.ToInt32(r["Id"], CultureInfo.InvariantCulture),
                Name = Str(r, "Name"),
                DeviceClass = Str(r, "DeviceClass"),
                Manufacturer = Str(r, "Manufacturer"),
                Version = Str(r, "Version"),
                DriverDate = Str(r, "DriverDate"),
                InfName = Str(r, "InfName"),
                Architecture = Str(r, "Architecture"),
                HardwareIds = Str(r, "HardwareIds"),
                IsSigned = r["IsSigned"] != DBNull.Value && Convert.ToInt32(r["IsSigned"], CultureInfo.InvariantCulture) != 0,
                FileName = Str(r, "FileName"),
                SizeBytes = r["SizeBytes"] == DBNull.Value ? 0 : Convert.ToInt64(r["SizeBytes"], CultureInfo.InvariantCulture),
                Sha256 = Str(r, "Sha256"),
                AddedDate = ParseDate(Str(r, "AddedDate")) ?? DateTime.MinValue,
                LastInstalledDate = ParseDate(Str(r, "LastInstalledDate"))
            };
        }

        private static string Str(IDataRecord r, string column)
        {
            object v = r[column];
            return v == DBNull.Value ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        private static DateTime? ParseDate(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTime?)null;
        }
    }
}

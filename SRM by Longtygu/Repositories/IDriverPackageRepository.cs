using SRM_by_Longtygu.Models;
using System;
using System.Collections.Generic;

namespace SRM_by_Longtygu.Repositories
{
    public interface IDriverPackageRepository
    {
        IEnumerable<DriverPackage> GetAll();
        DriverPackage FindBySha256(string sha256);
        int Add(DriverPackage package);
        void MarkInstalled(int id, DateTime when);
        void Delete(int id);
    }
}

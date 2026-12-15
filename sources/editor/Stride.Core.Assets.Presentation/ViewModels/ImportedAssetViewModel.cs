// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
#nullable disable
using System;
using System.Linq;
using System.Threading.Tasks;
using Stride.Core.Diagnostics;

namespace Stride.Core.Assets.Presentation.ViewModels
{
    public class ImportedAssetViewModel<TAsset> : AssetViewModel<TAsset> where TAsset : Asset
    {
        public ImportedAssetViewModel(AssetViewModelConstructionParameters parameters) : base(parameters)
        {
        }

        protected virtual IAssetImporter GetImporter()
        {
            return null;
        }

        protected virtual void PrepareImporterInputParametersForUpdateFromSource(PropertyCollection importerInputParameters, TAsset asset)
        {
            // Do nothing by default
        }

        protected virtual bool IsMatchingImportedAsset(TAsset importedAsset)
        {
            return true;
        }

        protected virtual void UpdateAssetFromSource(TAsset assetToMerge)
        {
            // Do nothing by default
        }

        protected internal sealed override async Task<Action> PrepareUpdateFromSource(Logger logger)
        {
            var importer = GetImporter();
            if (importer == null)
                return null;

            var importParameters = new AssetImporterParameters { Logger = logger };
            PrepareImporterInputParametersForUpdateFromSource(importParameters.InputParameters, Asset);
            importParameters.SelectedOutputTypes.Add(AssetType, true);
            try
            {
                var newAsset = await Task.Run(() => importer.Import(Asset.MainSource, importParameters).SingleOrDefault(x => x.Asset is TAsset asset && IsMatchingImportedAsset(asset)));
                if (newAsset == null)
                    return null;

                return () =>
                {
                    try
                    {
                        UpdateAssetFromSource((TAsset)newAsset.Asset);
                    }
                    catch (Exception e)
                    {
                        LogUpdateError(logger, e);
                    }
                };
            }
            catch (Exception e)
            {
                LogUpdateError(logger, e);
                return null;
            }
        }

        private void LogUpdateError(Logger logger, Exception e)
        {
            logger.Error($"An exception occurred while updating asset [{Url}] from its source(s).", e);
        }
    }
}

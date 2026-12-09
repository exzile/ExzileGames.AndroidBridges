using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Android.BillingClient.Api;

namespace AndroidBillingBridge.Interop
{
    /// <summary>Queries Play Billing through the native product-details callback.</summary>
    public static class PlayBillingCatalog
    {
        /// <summary>Returns the response and any products that Google Play could fetch.</summary>
        public static Task<(BillingResult Result, IList<ProductDetails> Products)> Query(
            BillingClient billing, QueryProductDetailsParams request)
        {
            var completion = new TaskCompletionSource<(BillingResult, IList<ProductDetails>)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // BillingClient 9.1's managed async helper calls a missing Java constructor.
            // Read the result object supplied by Google Play through its native callback.
            billing.QueryProductDetails(request, new Listener(completion));
            return completion.Task;
        }

        sealed class Listener(TaskCompletionSource<(BillingResult, IList<ProductDetails>)> completion)
            : Java.Lang.Object, IProductDetailsResponseListener
        {
            public void OnProductDetailsResponse(BillingResult result, QueryProductDetailsResult details)
            {
                try
                {
                    var products = result.ResponseCode == BillingResponseCode.Ok
                        ? details?.ProductDetailsList : null;
                    completion.TrySetResult((result, products ?? Array.Empty<ProductDetails>()));
                }
                catch (Exception error)
                {
                    completion.TrySetException(error);
                }
            }
        }
    }
}

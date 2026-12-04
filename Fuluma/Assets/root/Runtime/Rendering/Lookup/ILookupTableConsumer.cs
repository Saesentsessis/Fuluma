namespace Saesentsessis.Fuluma.Rendering.Lookup
{
	/// <summary>
	/// A user of the lookup tables (a light pass): at every settle (<see cref="LookupTableRegistry"/>, once per rendering
	/// context) it states the slices it needs now and how its tables are baked. A slice no consumer asks for any more is
	/// released after the largest release delay its last askers gave.
	/// </summary>
	internal interface ILookupTableConsumer
	{
		void CollectLookupRequests(LookupRequestList requests);
	}
}

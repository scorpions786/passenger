package org.eclipse.core.runtime;

/** Stands in for Eclipse's class of the name, and says what TEE hears outside Eclipse: that there is none. */
public final class Platform {
    private Platform() {
    }

    public static IProduct getProduct() {
        throw new NoClassDefFoundError("org/eclipse/core/runtime/Platform");
    }

    public static IBundleGroupProvider[] getBundleGroupProviders() {
        return new IBundleGroupProvider[0];
    }
}

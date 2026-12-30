package org.eclipse.core.runtime;

/** What TEE asks of Eclipse's type of the name. */
public interface IBundleGroupProvider {
    IBundleGroup[] getBundleGroups();
}
